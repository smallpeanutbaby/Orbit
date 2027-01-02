namespace Orbit.Application.Naming;

/// <summary>连接断开后对实例的处理结果。</summary>
public enum DisconnectResult
{
    /// <summary>实例已经移除。</summary>
    Removed,

    /// <summary>实例已经重新连接、仍在续约，或者早已注销，不需要处理。</summary>
    Kept,

    /// <summary>本节点过半的连接同时断开，多半是网络的问题，实例保留到租约过期。</summary>
    Suspicious
}
