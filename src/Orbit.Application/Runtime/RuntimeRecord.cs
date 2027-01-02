namespace Orbit.Application.Runtime;

/// <summary>数据库中的一份运行设置。恢复启动设置后保留记录，使修订号继续递增。</summary>
/// <param name="NodeId">节点标识，空串表示整个集群。</param>
/// <param name="Settings">设置的内容。</param>
/// <param name="Revision">修订号，同一集群内每次修改都更大。</param>
/// <param name="UpdatedAt">修改时间。</param>
/// <param name="Actor">修改人。</param>
public sealed record RuntimeRecord(string NodeId, RuntimeSettings Settings, long Revision, long UpdatedAt, string Actor)
{
    /// <summary>集群设置使用的节点标识。</summary>
    public const string Cluster = "";
}
