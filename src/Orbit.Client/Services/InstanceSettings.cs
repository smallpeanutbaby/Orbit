namespace Orbit.Client.Services;

/// <summary>注册或更新时的可选字段。null 表示未提供，更新时保留原有值。</summary>
/// <param name="Weight">权重，0 表示不接收流量。</param>
/// <param name="Enabled">是否允许发现为可用实例。</param>
/// <param name="Healthy">健康状态。</param>
/// <param name="Ephemeral">是否使用心跳租约，新建默认开启。</param>
/// <param name="Metadata">整组业务元数据，空字典只清空业务字段，不影响托管租约代次。</param>
public sealed record InstanceSettings(double? Weight = null, bool? Enabled = null, bool? Healthy = null,
    bool? Ephemeral = null, IReadOnlyDictionary<string, string>? Metadata = null);
