using Orbit.Domain.Auditing;

namespace Orbit.Application.Streaming;

/// <summary>业务事务成功提交后，在写入返回之前通知本机。通知不携带正文，其他节点的提交由定时检查发现。</summary>
public sealed class StreamSignal
{
    /// <summary>参数依次为集群和命名空间。处理方须立即返回，不能阻塞提交路径。</summary>
    internal event Action<string, string>? Committed;

    /// <summary>参数依次为集群和本次事务写入审计的变更。处理方须立即返回。</summary>
    internal event Action<string, IReadOnlyList<CommittedChange>>? Changed;

    /// <summary>先使内存中的旧内容失效，再唤醒变更读取循环。没有业务变更的事务不填写命名空间。</summary>
    public void Notify(string cluster, string? ns, IReadOnlyList<CommittedChange>? changes = null)
    {
        if (changes is { Count: > 0 }) Changed?.Invoke(cluster, changes);
        if (!string.IsNullOrEmpty(ns)) Committed?.Invoke(cluster, ns);
    }
}
