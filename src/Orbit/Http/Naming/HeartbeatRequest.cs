namespace Orbit.Http.Naming;

/// <summary>客户端可附带注册时的状态标记，避免为已被替换的端点续约。</summary>
internal sealed record HeartbeatRequest(string? Service, string? Ip, int Port, string? NamespaceId = null,
    string? Group = null, string? Zone = null, string? ExpectedState = null)
    : InstanceAddress(Service, Ip, Port, NamespaceId, Group, Zone);
