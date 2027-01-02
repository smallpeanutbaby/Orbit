namespace Orbit.Application.Naming;

/// <summary>实例的连接断开后怎样处理。</summary>
/// <param name="Grace">等待客户端重新连接的时间。为零时不提前移除，实例仍按租约过期。</param>
public sealed record DisconnectPolicy(TimeSpan Grace);
