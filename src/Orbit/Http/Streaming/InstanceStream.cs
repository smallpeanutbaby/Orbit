using Orbit.Application.Naming;
using Orbit.Application.Streaming;
using Orbit.Domain.Naming;

namespace Orbit.Http.Streaming;

/// <summary>临时实例保持的连接。只发送心跳，连接意外断开说明进程可能已经退出。</summary>
internal static class InstanceStream
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    internal static async Task Run(HttpRequest request, InstanceKey key, string registration)
    {
        var context = request.HttpContext;
        var services = context.RequestServices;
        var streams = services.GetRequiredService<OpenStreams>();
        using var ticket = streams.Enter() ??
            throw new ApiError(ApiErrorCode.NodeNotReady, "节点正在迁出连接，请改用其他节点。");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, streams.Stopped);
        var ct = stop.Token;
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct, ticket.Leaving);
        var access = new StreamAccess(request, permissions => permissions.Allows(key.Service, write: true));
        var connections = services.GetRequiredService<InstanceConnections>();
        var connection = await connections.Open(request.Scope(), key, registration, ct);
        var moved = false;
        try
        {
            EventWriter.Prepare(context.Response);
            while (await access.Current(ct))
            {
                await EventWriter.Send(context.Response, EventFrame.Ping, ct);
                await Task.Delay(Interval, idle.Token);
            }
            if (!context.Response.HasStarted) throw new ApiError(ApiErrorCode.PermissionDenied, "订阅授权已失效。");
            await EventWriter.Send(context.Response, EventFrame.Denied, ct);
        }
        catch (OperationCanceledException) when (ticket.Leaving.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            moved = true;
            await EventWriter.Move(context, EventFrame.Move, ct);
        }
        finally
        {
            // 节点停止和迁移连接时由客户端改连其他节点，只有对方断开才可能是进程退出。
            if (context.RequestAborted.IsCancellationRequested && !moved && !streams.Stopped.IsCancellationRequested)
                _ = services.GetRequiredService<LostInstances>().Handle(connection);
            else connections.Close();
        }
    }
}
