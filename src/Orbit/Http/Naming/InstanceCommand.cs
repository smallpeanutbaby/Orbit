using Orbit.Domain.Naming;

namespace Orbit.Http.Naming;

/// <summary>注册或编辑时提交的实例设置。缺省字段由领域层按操作类型决定使用默认值或保留旧值。</summary>
internal sealed record InstanceCommand(string? Service, string? Ip, int Port, string? NamespaceId = null,
    string? Group = null, string? Zone = null, double? Weight = null, bool? Enabled = null,
    bool? Healthy = null, bool? Ephemeral = null, Dictionary<string, string>? Metadata = null,
    string? ExpectedState = null) : InstanceAddress(Service, Ip, Port, NamespaceId, Group, Zone)
{
    internal InstancePatch Patch() => new(Weight, Enabled, Healthy, Ephemeral, Metadata);
}
