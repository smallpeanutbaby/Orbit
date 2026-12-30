namespace Orbit.Application.Streaming;

/// <summary>业务事务成功提交后通知本机的变更读取循环。通知不携带正文，其他节点的提交由循环定时发现。</summary>
public sealed class StreamSignal
{
    /// <summary>参数依次为集群和命名空间。处理方须立即返回，不能阻塞提交路径。</summary>
    internal event Action<string, string>? Committed;

    /// <summary>没有订阅者时不产生任何开销。</summary>
    public void Notify(string cluster, string ns) => Committed?.Invoke(cluster, ns);
}
