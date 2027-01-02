using System.IO.Compression;
using System.Net;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;

namespace Orbit.Client.Http;

/// <summary>
/// 使用 .NET 的 SSE 解析器消费无限响应。断线、限流和服务端错误按退避重新连接，协议和授权错误立即上报。
/// 节点准备停机或连接过多时会随心跳发送重连时间，此时立即改连其他节点。
/// </summary>
internal static class EventStream
{
    // 节点重启时所有订阅者同时断开，首次重连就要在较长的范围内错开，避免同时取回完整列表。
    private const int FirstDelay = 2000;
    private const int MaxDelay = 10_000;

    // decode 把一种业务事件转换为结果，不认识的事件类型返回 null。每次断线都交付一个 null，之后的首个事件来自新连接。
    internal static async IAsyncEnumerable<T?> Read<T>(OrbitTransport transport, string path,
        Func<string, byte[], T?> decode, string? cacheKey, [EnumeratorCancellation] CancellationToken ct) where T : class
    {
        var delay = FirstDelay;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var move = new Move();
            await using (var events = Connection(transport, path, decode, move, ct).GetAsyncEnumerator())
            {
                while (true)
                {
                    try
                    {
                        if (!await events.MoveNextAsync().ConfigureAwait(false)) break;
                    }
                    catch (OrbitException ex) when (ex.StatusCode is HttpStatusCode.Forbidden
                        or HttpStatusCode.Unauthorized or HttpStatusCode.NotFound)
                    {
                        if (cacheKey is not null) transport.Invalidate(cacheKey);
                        throw;
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested &&
                        (OrbitTransport.IsRetryable(ex) || ex is IOException)) { break; }
                    ct.ThrowIfCancellationRequested();
                    delay = FirstDelay;
                    transport.RequireCurrent();
                    yield return events.Current;
                }
            }

            // EOF 与暂时网络错误等价。服务订阅可立即停止路由，配置订阅保留已经生效的版本。
            ct.ThrowIfCancellationRequested();
            if (move.Within is null) transport.PreferNext();
            yield return null;
            if (move.Within is { } within)
            {
                await Task.Delay(within * Random.Shared.NextDouble(), ct).ConfigureAwait(false);
                continue;
            }
            await Task.Delay(Random.Shared.Next(100, delay), ct).ConfigureAwait(false);
            delay = Math.Min(MaxDelay, delay * 2);
        }
    }

    /// <summary>保持一条只有心跳的连接直到断开，由调用方决定何时重连。</summary>
    /// <returns>服务端要求改连其他节点时，返回应在多久之内重连。</returns>
    internal static async Task<TimeSpan?> HoldAsync(OrbitTransport transport, string path, Action opened, CancellationToken ct)
    {
        var move = new Move();
        await foreach (var _ in Connection<object>(transport, path, static (_, _) => null, move, ct, opened).ConfigureAwait(false)) { }
        return move.Within;
    }

    private sealed class Move
    {
        /// <summary>服务端要求改连时，应在这段时间内重新连接。</summary>
        internal TimeSpan? Within { get; set; }
    }

    private static async IAsyncEnumerable<T> Connection<T>(OrbitTransport transport, string path,
        Func<string, byte[], T?> decode, Move move, [EnumeratorCancellation] CancellationToken ct, Action? opened = null) where T : class
    {
        using var response = await transport.ConnectAsync(path, ct).ConfigureAwait(false);
        var type = response.Content.Headers.ContentType?.MediaType;
        if (!string.Equals(type, "text/event-stream", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("服务端未返回 SSE 事件流。");
        opened?.Invoke();
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var timeout = TimeSpan.FromSeconds(18);
        idle.CancelAfter(timeout);
        await using var body = await response.Content.ReadAsStreamAsync(idle.Token).ConfigureAwait(false);
        // HttpClient 开启自动解压时，这里已经没有 Content-Encoding。
        await using var stream = response.Content.Headers.ContentEncoding.Contains("gzip", StringComparer.OrdinalIgnoreCase)
            ? new GZipStream(body, CompressionMode.Decompress) : body;
        var parser = SseParser.Create(stream, (_, data) => data.ToArray());
        await foreach (var frame in parser.EnumerateAsync(idle.Token).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            if (frame.EventType == "denied")
                throw new OrbitException(HttpStatusCode.Forbidden, OrbitErrorCodes.PermissionDenied, "订阅授权已失效。");
            if (frame.EventType != "ping")
            {
                // 消费者处理上一帧的时间不占用网络读取超时。
                idle.CancelAfter(Timeout.InfiniteTimeSpan);
                yield return decode(frame.EventType, frame.Data)
                    ?? throw new InvalidDataException("未知的 Orbit 事件类型。");
            }
            if (parser.ReconnectionInterval != Timeout.InfiniteTimeSpan)
            {
                move.Within = TimeSpan.FromMilliseconds(Math.Min(parser.ReconnectionInterval.TotalMilliseconds, MaxDelay));
                transport.Leave(response.RequestMessage?.RequestUri);
                yield break;
            }
            idle.CancelAfter(timeout);
        }
    }
}
