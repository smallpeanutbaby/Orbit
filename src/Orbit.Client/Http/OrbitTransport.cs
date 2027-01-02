using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.ExceptionServices;
using System.Text;
using Orbit.Client.Snapshots;

namespace Orbit.Client.Http;

/// <summary>统一处理 HTTP 请求编码、账号附加和节点切换，不解析具体业务接口。</summary>
internal sealed class OrbitTransport(HttpClient http, IEnumerable<Uri> endpoints, string? username, string? password,
    string? expectedClusterId, SnapshotOptions? snapshots)
{
    // 服务端用内存副本响应时携带，值为副本最后一次与数据库核对的 Unix 毫秒时间。
    private const string CapturedAtHeader = "X-Orbit-Captured-At";
    private readonly HttpClient _http = http ?? throw new ArgumentNullException(nameof(http));
    private readonly Uri[] _nodes = Validate(endpoints);
    private readonly AuthenticationHeaderValue? _auth = Credentials(username, password);
    private readonly SnapshotStore? _snapshots = snapshots is null ? null : new(snapshots, expectedClusterId!, password);

    internal int NodeCount => _nodes.Length;

    // 并发调用共享最近成功的节点索引。每次调用在第一次尝试前读取一次。
    private int _preferred;

    // 节点可以用内存中 1 秒内核对过的内容响应。刚写入或收到通知后，其他节点可能还没有发现这次变更，
    // 这段时间内要求当前内容，否则可能读到旧内容后不再收到通知。
    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(2);
    private static readonly CacheControlHeaderValue Recent = new() { MaxAge = TimeSpan.FromSeconds(1) };
    private long _changedAt;

    private static AuthenticationHeaderValue? Credentials(string? username, string? password)
    {
        if (string.IsNullOrEmpty(username) && string.IsNullOrEmpty(password)) return null;
        if (string.IsNullOrEmpty(username) || string.IsNullOrEmpty(password))
            throw new ArgumentException("账号和密码须同时提供。", string.IsNullOrEmpty(username) ? nameof(username) : nameof(password));
        return new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}")));
    }

    private static Uri[] Validate(IEnumerable<Uri> endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        // 建立固定的去重列表，防止同一地址被重复列出时增加一次调用的重试次数。
        var nodes = endpoints.Distinct().ToArray();
        if (nodes.Length == 0 || nodes.Any(uri => uri is null || !uri.IsAbsoluteUri ||
            uri.Scheme is not ("http" or "https") || uri.Host.Length == 0 ||
            uri.UserInfo.Length != 0 || uri.PathAndQuery != "/" || uri.Fragment.Length != 0))
            throw new ArgumentException("请提供同一集群的 HTTP(S) 根地址。", nameof(endpoints));
        return nodes;
    }

    internal Task<T> GetAsync<T>(string path, CancellationToken ct) =>
        ExecuteAsync(HttpMethod.Get, path, null, JsonProtocol.Decode<T>, ct);

    /// <summary>读取数据库中断时仍能响应的接口，同时返回副本的时间。取自数据库时为空。</summary>
    internal async Task<(T Value, DateTimeOffset? CapturedAt)> GetCurrentOrCopyAsync<T>(string path, CancellationToken ct)
    {
        var best = await GetOnceAsync<T>(path, ct).ConfigureAwait(false);
        // 可能只有这个节点连不上数据库。其他节点能取得当前值时不使用副本。
        for (var other = 1; best.CapturedAt is not null && other < _nodes.Length; other++)
        {
            PreferNext();
            try
            {
                var next = await GetOnceAsync<T>(path, ct).ConfigureAwait(false);
                if (next.CapturedAt is null || next.CapturedAt > best.CapturedAt) best = next;
            }
            // 其余节点都已尝试过。
            catch (Exception ex) when (!ct.IsCancellationRequested && IsRetryable(ex)) { break; }
        }
        return best;
    }

    private async Task<(T Value, DateTimeOffset? CapturedAt)> GetOnceAsync<T>(string path, CancellationToken ct)
    {
        using var response = await SendRequest(HttpMethod.Get, path, null, stream: false, ct).ConfigureAwait(false);
        return (JsonProtocol.Decode<T>(await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false)), CapturedAt(response));
    }

    private static DateTimeOffset? CapturedAt(HttpResponseMessage response) =>
        response.Headers.TryGetValues(CapturedAtHeader, out var values) &&
        long.TryParse(values.First(), NumberStyles.None, CultureInfo.InvariantCulture, out var milliseconds) &&
        milliseconds <= DateTimeOffset.MaxValue.ToUnixTimeMilliseconds()
            ? DateTimeOffset.FromUnixTimeMilliseconds(milliseconds) : null;

    internal Task<T> SendAsync<T>(HttpMethod method, string path, object payload, CancellationToken ct) =>
        ExecuteAsync(method, path, JsonProtocol.Encode(payload), JsonProtocol.Decode<T>, ct);

    // 离线数据只能由带来源标志的显式读取接口返回，普通读取始终走网络。
    internal async Task<ReadResult<T>> ReadAsync<T>(string path, Func<Task<T>> fetch, CancellationToken ct,
        Func<T, DateTimeOffset?>? capturedAt = null)
    {
        if (_snapshots is not null)
            return await _snapshots.ReadAsync(path, fetch, ct, capturedAt).ConfigureAwait(false);
        var value = await fetch().ConfigureAwait(false);
        return capturedAt?.Invoke(value) is { } time ? new(value, time, true) : new(value, DateTimeOffset.UtcNow, false);
    }

    internal void Invalidate(string path) => _snapshots?.Invalidate(path);

    /// <summary>得知服务端内容已经变化，之后短时间内的读取都要求当前内容。</summary>
    internal void RequireCurrent() => Interlocked.Exchange(ref _changedAt, Stopwatch.GetTimestamp());

    private bool AcceptsRecent(HttpMethod method, string route) => method == HttpMethod.Get &&
        route is ApiRoute.Configs or ApiRoute.Services + "/instances" &&
        (Interlocked.Read(ref _changedAt) is var changed && (changed == 0 || Stopwatch.GetElapsedTime(changed) >= Settle));

    // 收到变更通知后调用。本地副本已是通知中的版本时保留，否则作废。
    internal Task InvalidateUnlessAsync<T>(string path, Func<T, bool> isCurrent) =>
        _snapshots?.InvalidateUnlessAsync(path, isCurrent) ?? Task.CompletedTask;

    // DELETE 成功时没有正文，不能将空内容交给 JSON 解析器。
    internal Task DeleteAsync(string path, CancellationToken ct) =>
        ExecuteAsync(HttpMethod.Delete, path, null, static _ => true, ct);

    /// <summary>一次调用共用不可变的 JSON 字节快照，切换节点时重新创建请求消息。</summary>
    private async Task<T> ExecuteAsync<T>(HttpMethod method, string path, byte[]? body,
        Func<byte[], T> decode, CancellationToken ct)
    {
        using var response = await SendRequest(method, path, body, stream: false, ct).ConfigureAwait(false);
        return decode(await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
    }

    // 长连接与普通读取复用目标校验、账号密码、身份探测和节点切换。读取响应头后立即交给 SSE 解析器。
    internal Task<HttpResponseMessage> ConnectAsync(string path, CancellationToken ct) =>
        SendRequest(HttpMethod.Get, path, null, stream: true, ct);

    internal void PreferNext()
    {
        var index = Volatile.Read(ref _preferred);
        Interlocked.CompareExchange(ref _preferred, (index + 1) % _nodes.Length, index);
    }

    /// <summary>服务端请客户端离开 used 节点。随机选择另一个节点，避免全部集中到列表中的下一个。</summary>
    internal void Leave(Uri? used)
    {
        var index = Volatile.Read(ref _preferred);
        // 同一客户端的其他连接可能已经换过节点，此时跟随它的选择。
        if (_nodes.Length == 1 || _nodes[index].Authority != used?.Authority) return;
        Interlocked.CompareExchange(ref _preferred, (index + Random.Shared.Next(1, _nodes.Length)) % _nodes.Length, index);
    }

    private async Task<HttpResponseMessage> SendRequest(HttpMethod method, string path, byte[]? body, bool stream,
        CancellationToken ct)
    {
        // 结果不明的写入也可能已经生效，无论是否成功都要求之后的读取取得当前内容。
        if (method == HttpMethod.Get || path is ApiRoute.Heartbeat or ApiRoute.Configs + "/watch")
            return await SendToNodes(method, path, body, stream, ct).ConfigureAwait(false);
        try { return await SendToNodes(method, path, body, stream, ct).ConfigureAwait(false); }
        finally { RequireCurrent(); }
    }

    private async Task<HttpResponseMessage> SendToNodes(HttpMethod method, string path, byte[]? body, bool stream,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        // 路由只接受固定路径。编码后的参数保留在查询部分，避免影响心跳路径匹配。
        var route = path.Split('?', 2)[0];
        if (!route.StartsWith('/') || route.StartsWith("//", StringComparison.Ordinal) ||
            route.Contains('%') || route.Split('/').Any(p => p is "." or "..") ||
            path.Contains('\\') || path.Contains('#') || path.Any(char.IsControl))
            throw new ArgumentException("路径必须从单个 / 开始，禁止绝对地址、路径跳转和片段。", nameof(path));

        // 只重发读取和续约。即便是条件更新，前一节点也可能已提交，调用方应先核对状态。
        var canRetry = method == HttpMethod.Get || (method == HttpMethod.Post && route == ApiRoute.Heartbeat);
        var start = Volatile.Read(ref _preferred);
        ExceptionDispatchInfo? outage = null;
        for (var attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var index = (start + attempt) % _nodes.Length;
            var node = _nodes[index];
            var target = new Uri(node, path);
            // URI 合并后再核对协议与主机端口，校验通过后才附加账号和密码。
            if (target.Scheme != node.Scheme || target.Authority != node.Authority || target.UserInfo.Length != 0)
                throw new ArgumentException("请求地址超出节点范围。", nameof(path));
            // 身份探测本身是安全读取。即使本次业务是写入，也可在写入发送前换节点。
            if (expectedClusterId is not null)
            {
                try
                {
                    var identity = await IdentifyAsync(node, ct).ConfigureAwait(false);
                    if (identity.ClusterId != expectedClusterId)
                    {
                        if (attempt + 1 < _nodes.Length) continue;
                        // 其他集群的节点不参与故障判断。保留本集群的临时错误供续约和订阅重连。
                        outage?.Throw();
                        throw new InvalidDataException("没有可用的同集群节点，请检查节点地址和集群标识。");
                    }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && IsTransient(ex))
                {
                    if (attempt + 1 == _nodes.Length) throw;
                    outage = ExceptionDispatchInfo.Capture(ex);
                    continue;
                }
            }

            using var request = new HttpRequestMessage(method, target);
            request.Headers.Authorization = _auth;
            if (AcceptsRecent(method, route)) request.Headers.CacheControl = Recent;
            if (body is not null)
            {
                request.Content = new ByteArrayContent(body);
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
            }
            try
            {
                if (stream)
                {
                    request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
                    request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("gzip"));
                }
                var completion = stream ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead;
                var response = await _http.SendAsync(request, completion, ct).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    using (response) throw await ErrorAsync(response, stream, ct).ConfigureAwait(false);
                }
                Volatile.Write(ref _preferred, index);
                // 自定义的处理程序可能没有设置，离开节点时要用它的地址。
                response.RequestMessage ??= request;
                return response;
            }
            // 被限流的请求没有执行，写入也可以换一个节点。
            catch (Exception ex) when ((canRetry || ex is OrbitException { StatusCode: HttpStatusCode.TooManyRequests }) && attempt + 1 < _nodes.Length &&
                                       !ct.IsCancellationRequested && IsTransient(ex))
            {
                outage = ExceptionDispatchInfo.Capture(ex);
            }
        }
    }

    private async Task<NodeIdentity> IdentifyAsync(Uri node, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(node, "/api/v1/identity"));
        request.Headers.Authorization = _auth;
        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        // 旧节点缺少身份接口时，绝不能把这个 404 当成业务租约已丢失。
        if (response.StatusCode == HttpStatusCode.NotFound)
            throw new InvalidDataException("服务端不支持节点身份校验。");
        if (!response.IsSuccessStatusCode)
        {
            var (code, detail) = JsonProtocol.DecodeError(bytes);
            throw new OrbitException(response.StatusCode, code, detail);
        }
        return JsonProtocol.Decode<NodeIdentity>(bytes);
    }

    private static async Task<OrbitException> ErrorAsync(HttpResponseMessage response, bool stream, CancellationToken ct)
    {
        if (!stream)
        {
            var (code, detail) = JsonProtocol.DecodeError(await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
            return new(response.StatusCode, code, detail);
        }
        // SSE 的临时故障不等待错误正文，代理未结束响应时也能及时切换。
        var error = new OrbitException(response.StatusCode, null, null);
        if (IsRetryable(error)) return error;
        // 其他错误会结束订阅。短暂等待正文以取得原因，读取失败时仍按状态码报告。
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            await response.Content.LoadIntoBufferAsync(64 * 1024, limit.Token).ConfigureAwait(false);
            var (code, detail) = JsonProtocol.DecodeError(await response.Content.ReadAsByteArrayAsync(limit.Token).ConfigureAwait(false));
            return new(response.StatusCode, code, detail);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            ex is OperationCanceledException or HttpRequestException or IOException) { return error; }
    }

    // 调用方取消已在异常过滤器中排除。HttpClient 的单次超时也可能表现为取消异常。
    internal static bool IsTransient(Exception error) => error switch
    {
        OperationCanceledException or TimeoutException => true,
        HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests or HttpStatusCode.BadGateway
            or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout } => true,
        HttpRequestException { StatusCode: null } e => e.HttpRequestError is HttpRequestError.Unknown
            or HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError or HttpRequestError.ResponseEnded,
        _ => false
    };

    // 后台续约和订阅可安全重复，单次限流、停机（499）或服务端内部错误不代表租约或授权失效。
    // 一次性调用不使用此范围，避免把 500 当作网络故障并返回离线数据。
    internal static bool IsRetryable(Exception error) => IsTransient(error) ||
        error is OrbitException { StatusCode: { } status } && (int)status is 408 or 429 or 499 or >= 500;
}
