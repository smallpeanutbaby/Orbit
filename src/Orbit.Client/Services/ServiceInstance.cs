namespace Orbit.Client.Services;

/// <summary>服务端返回的实例快照。可将 StateTag 用于后续更新或注销。</summary>
/// <param name="NamespaceId">命名空间。</param>
/// <param name="Group">分组。</param>
/// <param name="Service">服务名。</param>
/// <param name="Zone">实例可用区。</param>
/// <param name="Ip">业务地址。</param>
/// <param name="Port">业务端口。</param>
/// <param name="Weight">流量权重。</param>
/// <param name="Enabled">是否已启用。</param>
/// <param name="Healthy">是否健康。</param>
/// <param name="Ephemeral">是否需要续约。</param>
/// <param name="Metadata">业务元数据。</param>
/// <param name="LastBeat">最近心跳时间，Unix 毫秒。</param>
/// <param name="StateTag">可编辑状态的并发标记。</param>
public sealed record ServiceInstance(
    string NamespaceId, string Group, string Service, string Zone, string Ip, int Port,
    double Weight, bool Enabled, bool Healthy, bool Ephemeral, IReadOnlyDictionary<string, string> Metadata,
    long LastBeat, string StateTag);
