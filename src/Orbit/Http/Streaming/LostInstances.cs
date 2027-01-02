using Orbit.Application.Naming;
using Orbit.Application.Operations;

namespace Orbit.Http.Streaming;

/// <summary>在后台处理意外断开的实例连接，不占用已经结束的请求。</summary>
internal sealed class LostInstances(InstanceConnections connections, RuntimeMetrics metrics, ILogger<LostInstances> log)
{
    private const int WarningIntervalMs = 10_000;
    private long _warnAt;

    internal async Task Handle(InstanceConnection connection)
    {
        try
        {
            switch (await connections.Lose(connection))
            {
                case DisconnectResult.Removed:
                    metrics.Count("instance_disconnects");
                    log.LogInformation("实例 {Instance} 的连接已断开，没有等到租约过期就移除。", connection.Target);
                    break;
                case DisconnectResult.Suspicious when FirstWarning():
                    log.LogWarning("本节点过半的实例连接同时断开，可能是网络或负载均衡中断，这些实例保留到租约过期。");
                    break;
            }
        }
        // 实例仍会按租约过期，数据库故障由节点续约报告。
        catch (Exception error)
        {
            log.LogWarning("连接断开后未能移除实例 {Instance}，将等待租约过期。类型 {Error}，原因 {Reason}",
                connection.Target, error.GetType().Name, error.Message);
        }
    }

    // 大量连接同时断开时只记录一次。
    private bool FirstWarning()
    {
        var (now, until) = (Environment.TickCount64, Interlocked.Read(ref _warnAt));
        return now >= until && Interlocked.CompareExchange(ref _warnAt, now + WarningIntervalMs, until) == until;
    }
}
