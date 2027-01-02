using System.Text.Json;
using Orbit.Domain.Common;

namespace Orbit.Domain.Naming;

/// <summary>
/// 管理员为一个实例地址保存的设置，优先于应用注册时提交的值。实例过期、注销或重新注册后仍然有效，直到管理员撤销。
/// </summary>
/// <param name="Key">实例地址。可以在实例注册之前保存。</param>
/// <param name="Weight">覆盖后的权重，为空时使用应用的值。</param>
/// <param name="Enabled">覆盖后的启用状态，为空时使用应用的值。</param>
/// <param name="Metadata">与应用的元数据合并，同名的键以这里为准。为空时不改动元数据。</param>
/// <param name="Own">应用自己提交的设置，撤销时据此恢复。实例还没有注册过时为空。</param>
/// <param name="Actor">最近一次保存的账号。</param>
/// <param name="UpdatedAt">最近一次保存的数据库时间。</param>
public sealed record InstanceOverride(
    InstanceKey Key,
    double? Weight,
    bool? Enabled,
    Dictionary<string, string>? Metadata,
    OwnSettings? Own,
    string Actor,
    long UpdatedAt)
{
    /// <summary>覆盖用的元数据上限。与应用的元数据分开计算，运维设置不会让应用注册失败。</summary>
    public const int MetadataLimit = 4 * 1024;

    /// <summary>在已有设置上合并一次修改，没有填写的字段保留原来的覆盖。</summary>
    public static InstanceOverride Merge(InstanceKey key, InstanceOverride? current, InstancePatch patch, string actor, long now)
    {
        if (patch.Healthy is not null || patch.Ephemeral is not null)
            throw Fault.Invalid("运维设置只能覆盖 weight、enabled 和 metadata。");
        if (patch.Weight is null && patch.Enabled is null && patch.Metadata is null)
            throw Fault.Invalid("请至少填写 weight、enabled 和 metadata 中的一项。");
        if (patch.Weight is { } weight) Instance.CheckWeight(weight);
        if (patch.Metadata is { } metadata)
        {
            if (metadata.Values.Any(value => value is null)) throw Fault.Invalid("metadata 的值必须为字符串。");
            if (metadata.ContainsKey(InstancePatch.RegistrationKey))
                throw new Fault(ErrorCode.InstanceRegistrationLocked, "不能修改实例的托管租约代次。");
            if (JsonSerializer.SerializeToUtf8Bytes(metadata, InstancePatch.SizeOptions).Length > MetadataLimit)
                throw new Fault(ErrorCode.MetadataTooLarge, "运维设置的元数据不能超过 4 KiB。");
        }
        return new(key, patch.Weight ?? current?.Weight, patch.Enabled ?? current?.Enabled,
            patch.Metadata ?? current?.Metadata, current?.Own, actor, now);
    }

    /// <summary>用运维设置覆盖应用的值。心跳时间、健康状态和持久性始终来自实例本身。</summary>
    public Instance Cover(Instance host)
    {
        var metadata = host.Metadata;
        if (Metadata is { Count: > 0 })
        {
            metadata = new(metadata, StringComparer.Ordinal);
            foreach (var (name, value) in Metadata) metadata[name] = value;
        }
        return host with { Weight = Weight ?? host.Weight, Enabled = Enabled ?? host.Enabled, Metadata = metadata };
    }

    /// <summary>还原为应用自己提交的设置。</summary>
    public Instance Reveal(Instance host) => Own is null ? host
        : host with { Weight = Own.Weight, Enabled = Own.Enabled, Metadata = Own.Metadata };
}
