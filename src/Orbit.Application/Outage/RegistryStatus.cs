namespace Orbit.Application.Outage;

/// <summary>本节点代替数据库登记实例的情况，供日志、告警和指标使用。</summary>
/// <param name="IsDown">本节点无法访问数据库。</param>
/// <param name="Obstacle">不能使用内存登记的原因。为空时，数据库中断后由内存响应。</param>
/// <param name="Instances">内存中的实例数。</param>
/// <param name="Unsaved">还没有写回数据库的变更数。</param>
/// <param name="Rejected">写回数据库时因为内容无法保存而放弃的变更总数。</param>
/// <param name="Unreachable">联系不上的在线节点。</param>
public sealed record RegistryStatus(bool IsDown, string? Obstacle, int Instances, int Unsaved, long Rejected,
    IReadOnlyList<UnreachablePeer> Unreachable)
{
    /// <summary>正在代替数据库登记实例。</summary>
    public bool IsServing => IsDown && Obstacle is null;
}
