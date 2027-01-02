using System.Buffers;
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
    private static readonly TimeSpan LeaveTime = TimeSpan.FromSeconds(1);

    internal static async Task Run(HttpRequest request, StreamTarget target, StreamClient client, Func<Permissions, bool> allows,
        Func<StreamSnapshot, Permissions, IReadOnlyList<byte[]>> select,
        bool paced = false, bool compressible = false, Func<long>? revision = null)
    {
        var context = request.HttpContext;
        var services = context.RequestServices;
        var streams = services.GetRequiredService<OpenStreams>();
        using var ticket = streams.Enter() ??
            throw new ApiError(ApiErrorCode.NodeNotReady, "节点正在迁出连接，请改用其他节点。");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, streams.Stopped);
        var ct = stop.Token;
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct, ticket.Leaving);
        var response = context.Response;
        var access = new StreamAccess(request, allows);
        var metrics = services.GetRequiredService<RuntimeMetrics>().Push(target.Kind);
        await using var connection = await ActiveConnection.Open(request, services.GetRequiredService<Subscriptions>(),
            client, "sse", [target], ct);
        Prepare(response);
        if (compressible) response.Headers.Vary = "Accept-Encoding";
        var compressed = compressible && AcceptsGzip(request);
        ReadOnlyMemory<byte> Pack(byte[] frame) => compressed ? EventFrame.Compress(frame) : frame;
        using var view = services.GetRequiredService<ChangeFeed>().Observe(request.Scope().ClusterId, target);
        var heartbeatAt = NextHeartbeat();
        var resumeAt = 0L;
        var started = false;
        Permissions? granted = null;
        try { await Push(); }
        catch (OperationCanceledException) when (ticket.Leaving.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            if (!response.HasStarted) throw new ApiError(ApiErrorCode.NodeNotReady, "节点正在迁出连接，请改用其他节点。");
            await Move(context, Pack(EventFrame.Move), ct);
        }
        return;

        async Task Push()
        {
            while (true)
            {
                StreamSnapshot? snapshot;
                bool allowed, beat = false;
                long? changedAt = null;
                if (heartbeatAt - Environment.TickCount64 is var left and > 0)
                {
                    if (resumeAt - Environment.TickCount64 is var pause and > 0)
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(left, pause)), idle.Token);
                        continue;
                    }
                    if (!await view.WaitAsync(TimeSpan.FromMilliseconds(left), idle.Token)) continue;
                    changedAt = view.TakeChangeTime();
                    // 先取内容再核对授权，核对之后才提交的变更不会随本次推送发出。
                    snapshot = view[target];
                    started = true;
                    allowed = await access.Current(ct);
                }
                else
                {
                    beat = true;
                    snapshot = started ? view[target] : null;
                    var state = await services.GetRequiredService<ConnectionChecks>().CheckAsync(connection.Lease, access.Account, ct);
                    if (!state.Alive) return;
                    allowed = await access.StillAllowed(state.AccountVersion, ct);
                    heartbeatAt = NextHeartbeat();
                }
                if (!allowed)
                {
                    if (!response.HasStarted) throw new ApiError(ApiErrorCode.PermissionDenied, "订阅授权已失效。");
                    await Send(response, [Pack(EventFrame.Denied)], ct);
                    return;
                }
                // 授权改变后，即使内容没有变化，能看到的名称也可能不同。
                ReadOnlyMemory<byte>[] frames = snapshot is null || beat && ReferenceEquals(granted, access.Permissions) ? []
                    : [.. select(snapshot, granted = access.Permissions).Select(Pack)];
                if (frames.Length == 0 && !beat) continue;
                if (compressed && !response.HasStarted)
                {
                    // 确定不会改为返回错误之后才能声明压缩。
                    response.Headers.ContentEncoding = "gzip";
                    await response.Body.WriteAsync(EventFrame.GzipHeader, ct);
                }
                if (frames.Length == 0)
                {
                    await Send(response, [Pack(EventFrame.Ping)], ct);
                    continue;
                }
                var size = frames.Sum(frame => (long)frame.Length);
                if (paced) resumeAt = Environment.TickCount64 + Math.Min(MaxPauseMs, size * view.Observers(target) / BytesPerMs);
                try
                {
                    await Send(response, frames, ct);
                }
                catch (Exception) when (!streams.Stopped.IsCancellationRequested)
                {
                    metrics.Fail();
                    throw;
                }
                metrics.Record(size, changedAt);
                // 写出之后才记录，管理员看到的是已经发给客户端的修订号。
                if (revision is not null) connection.Lease.Notified(revision());
            }
        }
    }

    /// <summary>事件流不能被本机或反向代理缓冲。</summary>
    internal static void Prepare(HttpResponse response)
    {
        response.HttpContext.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
        response.Headers["X-Accel-Buffering"] = "no";
        response.ContentType = "text/event-stream; charset=utf-8";
    }

    /// <summary>请客户端改连其他节点。客户端收到后主动断开，旧版客户端不会断开，由服务端中断。</summary>
    internal static async Task Move(HttpContext context, ReadOnlyMemory<byte> frame, CancellationToken ct)
    {
        await Send(context.Response, frame, ct);
        await Task.Delay(LeaveTime, ct);
        context.Abort();
    }

    internal static Task Send(HttpResponse response, ReadOnlyMemory<byte> frame, CancellationToken ct) => Send(response, [frame], ct);

    private static bool AcceptsGzip(HttpRequest request) => request.GetTypedHeaders().AcceptEncoding
        .Any(item => item.Value.Equals("gzip", StringComparison.OrdinalIgnoreCase) && item.Quality is not 0);

    private static long NextHeartbeat() => (Environment.TickCount64 + HeartbeatMs) / SlotMs * SlotMs;

    private static async Task Send(HttpResponse response, IReadOnlyList<ReadOnlyMemory<byte>> frames, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pending = 0;
        foreach (var frame in frames)
            // 分块写出并逐块计时。大列表不会整个积压在内存中，接收较慢但仍有进展的连接也不会断开。
            for (var rest = frame; rest.Length > 0;)
            {
                var size = Math.Min(rest.Length, ChunkSize - pending);
                response.BodyWriter.Write(rest.Span[..size]);
                rest = rest[size..];
                // 很多小帧凑满一块再写出，不必逐帧调用网络接口。
                if ((pending += size) < ChunkSize) continue;
                await Flush();
                pending = 0;
            }
        if (pending > 0) await Flush();

        async Task Flush()
        {
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            await response.BodyWriter.FlushAsync(deadline.Token);
        }
    }
}
