using System.Text.Json;
using Orbit.Domain.Naming;

namespace Orbit.Infrastructure.Persistence.Rows;

/// <summary>将各驱动读取的整型状态标志和 JSON 文本映射到统一的实例模型。</summary>
internal sealed class HostRow
{
    /// <summary>业务所在的命名空间，对应 ns。</summary>
    public string NamespaceId { get; set; } = "";

    /// <summary>业务分组，对应 grp。</summary>
    public string GroupName { get; set; } = "";

    /// <summary>不带分组前缀的服务名。</summary>
    public string ServiceName { get; set; } = "";

    /// <summary>实例所属的机房或服务集群，对应 zone_name。</summary>
    public string ClusterName { get; set; } = "";

    /// <summary>注册时记录的实例地址，与端口共同定位端点。</summary>
    public string Ip { get; set; } = "";

    /// <summary>参与实例身份计算的服务端口。</summary>
    public int Port { get; set; }

    /// <summary>客户端选择端点时使用的权重，零权重实例不可用。</summary>
    public double Weight { get; set; }

    /// <summary>管理开关，数据库中的 1 表示启用。</summary>
    public int Enabled { get; set; }

    /// <summary>最后保存的健康标志，临时实例还需按心跳时间判断。</summary>
    public int Healthy { get; set; }

    /// <summary>临时实例标志，只有值为 1 的记录才参与租约过期清理。</summary>
    public int Ephemeral { get; set; }

    /// <summary>实例元数据的 JSON 字典。</summary>
    public string Metadata { get; set; } = "{}";

    /// <summary>最后一次记录的心跳时间，单位为 Unix 毫秒。</summary>
    public long LastBeat { get; set; }

    /// <summary>恢复持久化属性，保留原始心跳时刻，读取不会为实例续约。</summary>
    public Instance Map() => new(NamespaceId, GroupName, ServiceName, ClusterName, Ip, Port,
        Weight, Enabled == 1, Healthy == 1, Ephemeral == 1,
        JsonSerializer.Deserialize<Dictionary<string, string>>(Metadata) ?? [], LastBeat);
}
