namespace Orbit.Application.Runtime;

/// <summary>节点应当使用的运行设置。</summary>
/// <param name="Settings">集群和节点设置合并后的结果。</param>
/// <param name="Revision">两份设置中较大的修订号，节点生效后随续约上报。没有修改过时为零。</param>
public sealed record RuntimeOrder(RuntimeSettings Settings, long Revision)
{
    /// <summary>从集群和本节点的记录得到应当使用的设置。</summary>
    public static RuntimeOrder From(IReadOnlyCollection<RuntimeRecord> records, string nodeId, long now)
    {
        RuntimeSettings Find(string id) => records.FirstOrDefault(record => record.NodeId == id)?.Settings ?? RuntimeSettings.Empty;
        return new(RuntimeSettings.Merge(Find(RuntimeRecord.Cluster), Find(nodeId), now), Latest(records, nodeId));
    }

    /// <summary>影响一个节点的最近一次修改。</summary>
    internal static long Latest(IEnumerable<RuntimeRecord> records, string nodeId) =>
        records.Where(record => record.NodeId == RuntimeRecord.Cluster || record.NodeId == nodeId)
            .Select(record => record.Revision).DefaultIfEmpty(0).Max();
}
