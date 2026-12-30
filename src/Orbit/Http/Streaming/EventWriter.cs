using System.Diagnostics;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Orbit.Application.Streaming;
using Orbit.Domain.Identity;
using Orbit.Domain.Streaming;

namespace Orbit.Http.Streaming;

/// <summary>一个请求对应一条 SSE 连接。首帧是当前视图，后续只推送变更，不能把中断当作一次业务删除。</summary>
internal static class EventWriter
{
    private static readonly TimeSpan Heartbeat = TimeSpan.FromSeconds(5);

    internal static async Task Run(HttpRequest request, Subscriptions subscriptions, IHostApplicationLifetime lifetime,
        StreamTarget target, StreamClient client, Func<Permissions, bool> allows, Func<StreamSnapshot, object?> select)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(request.HttpContext.RequestAborted,
            lifetime.ApplicationStopping);
        var ct = stop.Token;
        var context = request.HttpContext;
        var response = context.Response;
        await using var connection = await ActiveConnection.Open(request, subscriptions, client, "sse", [target], ct);
        context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
        response.Headers["X-Accel-Buffering"] = "no";
        response.ContentType = "text/event-stream; charset=utf-8";
        var lastRenewal = Stopwatch.GetTimestamp();
        await foreach (var state in subscriptions.Observe(request.Scope().ClusterId, target, ct))
        {
            ct.ThrowIfCancellationRequested();
            var update = select(state);
            var due = Stopwatch.GetElapsedTime(lastRenewal) >= Heartbeat;
            if (update is null && !due) continue;
            if (!await StreamAccess.Allowed(request, allows, ct))
            {
                if (!response.HasStarted) throw new ApiError(403, "订阅授权已失效。");
                await Send(response, "event: denied\ndata: {}\n\n", ct);
                return;
            }
            if (due)
            {
                if (!await connection.Renew(ct)) return;
                lastRenewal = Stopwatch.GetTimestamp();
            }
            // Web 默认 JSON 编码将换行转义，单条事件的 data 始终只占一行。
            await Send(response, update is null ? "event: ping\ndata: {}\n\n" :
                $"event: {target.Kind}\ndata: {JsonSerializer.Serialize(update, JsonSerializerOptions.Web)}\n\n", ct);
        }
    }

    private static async Task Send(HttpResponse response, string frame, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        await response.WriteAsync(frame, deadline.Token);
        await response.Body.FlushAsync(deadline.Token);
    }
}
