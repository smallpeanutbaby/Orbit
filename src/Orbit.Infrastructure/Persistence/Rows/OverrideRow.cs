using System.Text.Json;
using Orbit.Domain.Naming;

namespace Orbit.Infrastructure.Persistence.Rows;

/// <summary>运维设置的存储格式。身份字段单独成列，可覆盖的字段合并为一段 JSON，以后增加字段不需要改表。</summary>
internal sealed class OverrideRow
{
    /// <summary>业务所在的命名空间，对应 ns。</summary>
    public string NamespaceId { get; set; } = "";

    /// <summary>业务分组，对应 grp。</summary>
    public string GroupName { get; set; } = "";

    /// <summary>不带分组前缀的服务名。</summary>
    public string ServiceName { get; set; } = "";

    /// <summary>实例所属的可用区，对应 zone_name。</summary>
    public string ClusterName { get; set; } = "";

    /// <summary>实例地址。</summary>
    public string Ip { get; set; } = "";

    /// <summary>实例端口。</summary>
    public int Port { get; set; }

    /// <summary>覆盖的值和应用自己的值，见 <see cref="Profile"/>。</summary>
    public string Content { get; set; } = "{}";

    /// <summary>最近一次保存的账号。</summary>
    public string Actor { get; set; } = "";

    /// <summary>最近一次保存的数据库时间。</summary>
    public long UpdatedAt { get; set; }

    /// <summary>还原为领域对象。</summary>
    public InstanceOverride Map()
    {
        var profile = JsonSerializer.Deserialize<Profile>(Content)!;
        return new(new(new(NamespaceId, GroupName, ServiceName), ClusterName, Ip, Port),
            profile.Weight, profile.Enabled, profile.Metadata, profile.Own, Actor, UpdatedAt);
    }

    /// <summary>写入存储的 JSON。</summary>
    internal static string Serialize(InstanceOverride item) =>
        JsonSerializer.Serialize(new Profile(item.Weight, item.Enabled, item.Metadata, item.Own));

    private sealed record Profile(double? Weight, bool? Enabled, Dictionary<string, string>? Metadata, OwnSettings? Own);
}
