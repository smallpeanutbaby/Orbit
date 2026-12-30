using System.Net;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;

namespace Orbit.Client.Http;

/// <summary>使用 .NET 的 SSE 解析器消费无限响应。断线、限流和服务端错误按退避重新连接，协议和授权错误立即上报。</summary>
internal static class EventStream
{
    // decode 把一种业务事件转换为结果，不认识的事件类型返回 null。每次断线都交付一个 null，之后的首个事件来自新连接。
    internal static async IAsyncEnumerable<T?> Read<T>(OrbitTransport transport, string path,
        Func<string, byte[], T?> decode, string cacheKey, [EnumeratorCancellation] CancellationToken ct) where T : class
    {
        var delay = 250;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            await using (var events = Connection(transport, path, decode, ct).GetAsyncEnumerator())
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
                        transport.Invalidate(cacheKey);
                        throw;
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested &&
                        (OrbitTransport.IsRetryable(ex) || ex is IOException)) { break; }
                    ct.ThrowIfCancellationRequested();
                    delay = 250;
                    yield return events.Current;
                }
            }

            // EOF 与暂时网络错误等价。服务订阅可立即停止路由，配置订阅保留已经生效的版本。
            ct.ThrowIfCancellationRequested();
            transport.PreferNext();
            yield return null;
            await Task.Delay(delay + Random.Shared.Next(delay / 3), ct).ConfigureAwait(false);
            delay = Math.Min(5000, delay * 2);
        }
    }

    private static async IAsyncEnumerable<T> Connection<T>(OrbitTransport transport, string path,
        Func<string, byte[], T?> decode, [EnumeratorCancellation] CancellationToken ct) where T : class
    {
        using var response = await transport.ConnectAsync(path, ct).ConfigureAwait(false);
        var type = response.Content.Headers.ContentType?.MediaType;
        if (!string.Equals(type, "text/event-stream", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("服务端未返回 SSE 事件流。");
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var timeout = TimeSpan.FromSeconds(18);
        idle.CancelAfter(timeout);
        await using var stream = await response.Content.ReadAsStreamAsync(idle.Token).ConfigureAwait(false);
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
            idle.CancelAfter(timeout);
        }
    }
}
