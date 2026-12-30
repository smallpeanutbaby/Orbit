using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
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

    internal static async Task Run(HttpRequest request, IHostApplicationLifetime lifetime,
        StreamTarget target, StreamClient client, Func<Permissions, bool> allows, Func<StreamSnapshot, object?> select)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(request.HttpContext.RequestAborted,
            lifetime.ApplicationStopping);
        var ct = stop.Token;
        var context = request.HttpContext;
        var services = context.RequestServices;
        var response = context.Response;
        var access = new StreamAccess(request, allows);
        await using var connection = await ActiveConnection.Open(request, services.GetRequiredService<Subscriptions>(),
            client, "sse", [target], ct);
        context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
        response.Headers["X-Accel-Buffering"] = "no";
        response.ContentType = "text/event-stream; charset=utf-8";
        using var view = services.GetRequiredService<ChangeFeed>().Observe(request.Scope().ClusterId, target);
        var heartbeatAt = NextHeartbeat();
        while (true)
        {
            string frame;
            bool allowed;
            if (heartbeatAt - Environment.TickCount64 is var left and > 0)
            {
                if (!await view.WaitAsync(TimeSpan.FromMilliseconds(left), ct) || select(view[target]) is not { } update) continue;
                allowed = await access.Allowed(ct);
                // Web 默认 JSON 编码将换行转义，单条事件的 data 始终只占一行。
                frame = $"event: {target.Kind}\ndata: {JsonSerializer.Serialize(update, JsonSerializerOptions.Web)}\n\n";
            }
            else
            {
                var state = await services.GetRequiredService<ConnectionChecks>().CheckAsync(connection.Lease, access.Account, ct);
                if (!state.Alive) return;
                allowed = await access.StillAllowed(state.AccountVersion, ct);
                frame = "event: ping\ndata: {}\n\n";
                heartbeatAt = NextHeartbeat();
            }
            if (!allowed)
            {
                if (!response.HasStarted) throw new ApiError(ApiErrorCode.PermissionDenied, "订阅授权已失效。");
                await Send(response, "event: denied\ndata: {}\n\n", ct);
                return;
            }
            await Send(response, frame, ct);
        }
    }

    private static long NextHeartbeat() => (Environment.TickCount64 + HeartbeatMs) / SlotMs * SlotMs;

    private static async Task Send(HttpResponse response, string frame, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        await response.WriteAsync(frame, deadline.Token);
        await response.Body.FlushAsync(deadline.Token);
    }
}
