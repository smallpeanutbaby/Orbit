using Microsoft.AspNetCore.Http.Features;
using Orbit.Application.Operations;
using Orbit.Application.Streaming;
using Orbit.Domain.Identity;
using Orbit.Domain.Streaming;

namespace Orbit.Http.Streaming;

/// <summary>一个请求对应一条 SSE 连接。首帧是当前视图，后续只推送变更，不能把中断当作一次业务删除。</summary>
internal static class EventWriter
{
    private const int HeartbeatMs = 5000;
    // 心跳对齐到整秒，同一秒到期的连接可以合并查询。实际间隔为 4 到 5 秒。
    private const int SlotMs = 1000;
    private const int ChunkSize = 64 * 1024;
    // 向全部订阅者推送一次的数据量越大，下一次推送间隔越久，期间的变更合并为一次。约为每秒 100 MiB。
    private const int BytesPerMs = 100 * 1024;
    private const int MaxPauseMs = 5000;
    private static readonly byte[] Ping = EventFrame.Encode("ping", new { });
    private static readonly byte[] Denied = EventFrame.Encode("denied", new { });

    internal static async Task Run(HttpRequest request, IHostApplicationLifetime lifetime,
        StreamTarget target, StreamClient client, Func<Permissions, bool> allows, Func<StreamSnapshot, byte[]?> select,
        bool paced = false, bool compressible = false)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(request.HttpContext.RequestAborted,
            lifetime.ApplicationStopping);
        var ct = stop.Token;
        var context = request.HttpContext;
        var services = context.RequestServices;
        var response = context.Response;
        var access = new StreamAccess(request, allows);
        var metrics = services.GetRequiredService<RuntimeMetrics>().Push(target.Kind);
        await using var connection = await ActiveConnection.Open(request, services.GetRequiredService<Subscriptions>(),
            client, "sse", [target], ct);
        context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
        response.Headers["X-Accel-Buffering"] = "no";
        response.ContentType = "text/event-stream; charset=utf-8";
        if (compressible) response.Headers.Vary = "Accept-Encoding";
        var compressed = compressible && AcceptsGzip(request);
        var ping = compressed ? EventFrame.Compress(Ping) : Ping;
        using var view = services.GetRequiredService<ChangeFeed>().Observe(request.Scope().ClusterId, target);
        var heartbeatAt = NextHeartbeat();
        var resumeAt = 0L;
        while (true)
        {
            byte[] frame;
            bool allowed;
            long? changedAt = null;
            if (heartbeatAt - Environment.TickCount64 is var left and > 0)
            {
                if (resumeAt - Environment.TickCount64 is var pause and > 0)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(left, pause)), ct);
                    continue;
                }
                if (!await view.WaitAsync(TimeSpan.FromMilliseconds(left), ct)) continue;
                changedAt = view.TakeChangeTime();
                if (select(view[target]) is not { } update) continue;
                allowed = await access.Current(ct);
                frame = compressed ? EventFrame.Compress(update) : update;
                if (paced)
                    resumeAt = Environment.TickCount64 +
                        Math.Min(MaxPauseMs, frame.Length * (long)view.Observers(target) / BytesPerMs);
            }
            else
            {
                var state = await services.GetRequiredService<ConnectionChecks>().CheckAsync(connection.Lease, access.Account, ct);
                if (!state.Alive) return;
                allowed = await access.StillAllowed(state.AccountVersion, ct);
                frame = ping;
                heartbeatAt = NextHeartbeat();
            }
            if (!allowed)
            {
                if (!response.HasStarted) throw new ApiError(ApiErrorCode.PermissionDenied, "订阅授权已失效。");
                await Send(response, compressed ? EventFrame.Compress(Denied) : Denied, ct);
                return;
            }
            if (compressed && !response.HasStarted)
            {
                // 确定不会改为返回错误之后才能声明压缩。
                response.Headers.ContentEncoding = "gzip";
                await response.Body.WriteAsync(EventFrame.GzipHeader, ct);
            }
            if (frame == ping)
            {
                await Send(response, frame, ct);
                continue;
            }
            try
            {
                await Send(response, frame, ct);
            }
            catch (Exception) when (!lifetime.ApplicationStopping.IsCancellationRequested)
            {
                metrics.Fail();
                throw;
            }
            metrics.Record(frame.Length, changedAt);
        }
    }

    private static bool AcceptsGzip(HttpRequest request) => request.GetTypedHeaders().AcceptEncoding
        .Any(item => item.Value.Equals("gzip", StringComparison.OrdinalIgnoreCase) && item.Quality is not 0);

    private static long NextHeartbeat() => (Environment.TickCount64 + HeartbeatMs) / SlotMs * SlotMs;

    private static async Task Send(HttpResponse response, ReadOnlyMemory<byte> frame, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // 分块写出并逐块计时。大列表不会整个积压在内存中，接收较慢但仍有进展的连接也不会断开。
        while (frame.Length > 0)
        {
            var size = Math.Min(frame.Length, ChunkSize);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            await response.Body.WriteAsync(frame[..size], deadline.Token);
            frame = frame[size..];
        }
        await response.Body.FlushAsync(deadline.Token);
    }
}
