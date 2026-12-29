namespace Orbit.Domain.Naming;

/// <summary>null 表示未提供此字段。提供 Metadata 时整体替换，空字典可用于清除元数据。</summary>
public sealed record InstancePatch(
    double? Weight,
    bool? Enabled,
    bool? Healthy,
    bool? Ephemeral,
    Dictionary<string, string>? Metadata);
