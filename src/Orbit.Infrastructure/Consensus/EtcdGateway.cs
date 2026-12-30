using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using Orbit.Domain.Common;

namespace Orbit.Infrastructure.Consensus;

/// <summary>调用 etcd v3 JSON 网关。仅连接显式配置的地址，短超时和总预算共同限制事务占锁时间。</summary>
internal sealed class EtcdGateway : IDisposable
{
    private readonly HttpClient _client;
    internal Uri[] Endpoints { get; }

    internal EtcdGateway(string? endpoints, string? token)
    {
        Endpoints = (endpoints ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(value => Uri.TryCreate(value, UriKind.Absolute, out var url)
                && (url.Scheme == "https" || url.IsLoopback && url.Scheme == "http")
                && url.UserInfo.Length + url.Fragment.Length + url.Query.Length == 0 && url.AbsolutePath == "/"
                ? url : throw new InvalidOperationException("etcd 地址应为 HTTPS 根地址，本机开发允许 HTTP 回环地址。"))
            .Distinct().ToArray();
        if (Endpoints.Length > 9 || endpoints is not null && Endpoints.Length < 3)
            throw new InvalidOperationException("Orbit__Consensus__Endpoints 需提供 3 到 9 个不同的 etcd 地址。");
        _client = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseCookies = false, UseProxy = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        }) { Timeout = TimeSpan.FromMilliseconds(850), MaxResponseContentBufferSize = 128 * 1024 };
        if (!string.IsNullOrEmpty(token)) _client.DefaultRequestHeaders.Add("Authorization", token);
    }

    // 超时可能发生在服务端已确认之后。重试只重复提交同一持有者，允许序号跳过。
    internal async Task<JsonElement?> Send(Uri endpoint, string path, object payload, CancellationToken ct)
    {
        try
        {
            using var response = await _client.PostAsJsonAsync(new Uri(endpoint, path), payload, ct);
            if (!response.IsSuccessStatusCode) return null;
            var result = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
            return result.ValueKind == JsonValueKind.Object ? result : null;
        }
        catch (Exception error) when (!ct.IsCancellationRequested &&
            error is HttpRequestException or OperationCanceledException or JsonException or IOException)
        {
            return null;
        }
    }

    private int _preferred;
    private long _stalled;

    /// <summary>最近一次未得到多数派应答的请求晚于指定时刻开始。任意一次请求成功后恢复。</summary>
    internal bool Stalled(long since = 0) => Volatile.Read(ref _stalled) > since;

    internal async Task<JsonElement> Request(string path, object payload, string? group, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            var start = Volatile.Read(ref _preferred);
            for (var i = 0; i < Endpoints.Length; i++)
            {
                var index = (start + i) % Endpoints.Length;
                var result = await Send(Endpoints[index], path, payload, timeout.Token);
                if (result is not { } reply || !reply.TryGetProperty("header", out var header)) continue;
                if (group is not null && header.GetProperty("cluster_id").GetString() != group) throw Unavailable();
                Volatile.Write(ref _preferred, index);
                Volatile.Write(ref _stalled, 0);
                return reply;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        Volatile.Write(ref _stalled, started);
        throw Unavailable();
    }

    internal static Fault Unavailable() => new(ErrorCode.WriteNotConfirmed, "未取得多数派写入确认，请检查投票成员及主库身份。");

    public void Dispose() => _client.Dispose();
}
