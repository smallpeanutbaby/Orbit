namespace Orbit.Application.Clusters;

/// <summary>节点续约时取得的连接迁移要求。</summary>
/// <param name="Draining">迁出全部 SSE 连接并拒绝新的连接，直到管理员取消或节点重启。</param>
/// <param name="Move">为平衡负载额外迁出的连接数，只执行一次。</param>
public sealed record NodeOrder(bool Draining, int Move);
