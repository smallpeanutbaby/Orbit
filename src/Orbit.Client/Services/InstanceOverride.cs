namespace Orbit.Client.Services;

/// <summary>管理员为一个实例地址保存的设置，优先于应用注册时提交的值，直到撤销。没有覆盖的字段为空。</summary>
/// <param name="Service">业务服务名。</param>
/// <param name="Ip">实例地址。</param>
/// <param name="Port">实例端口。</param>
/// <param name="NamespaceId">命名空间。</param>
/// <param name="Group">服务分组。</param>
/// <param name="Zone">可用区。</param>
/// <param name="Weight">覆盖后的权重。</param>
/// <param name="Enabled">覆盖后的启用状态。</param>
/// <param name="Metadata">与应用的元数据合并，同名的键以这里为准。</param>
/// <param name="Own">应用自己提交的设置，实例从未注册过时为空。</param>
/// <param name="Actor">最近一次保存的账号。</param>
/// <param name="UpdatedAt">最近一次保存的时间，单位为 Unix 毫秒。</param>
public sealed record InstanceOverride(string Service, string Ip, int Port, string NamespaceId, string Group, string Zone,
    double? Weight, bool? Enabled, IReadOnlyDictionary<string, string>? Metadata, OwnSettings? Own, string Actor, long UpdatedAt);
