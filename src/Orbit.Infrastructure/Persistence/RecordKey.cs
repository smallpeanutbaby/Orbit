using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Orbit.Domain.Configuration;
using Orbit.Domain.Naming;

namespace Orbit.Infrastructure.Persistence;

/// <summary>业务表及旧库导入共用的键编码。字段顺序与编码方式属于存储格式，改变它们需要同步迁移已有记录。</summary>
internal static class RecordKey
{
    /// <summary>实例身份包含服务端集群和服务集群。端口固定使用区域无关的十进制格式。</summary>
    public static string Host(string cluster, InstanceKey key) =>
        Encode(cluster, key.Service.NamespaceId, key.Service.GroupName, key.Service.ServiceName,
            key.ClusterName, key.Ip, key.Port.ToString(CultureInfo.InvariantCulture));

    /// <summary>服务设置的主键，与实例所属的可用区和地址无关。</summary>
    public static string Service(string cluster, ServiceKey key) =>
        Encode(cluster, key.NamespaceId, key.GroupName, key.ServiceName);

    /// <summary>同一配置的所有修订共享一个逻辑键。</summary>
    public static string Config(string cluster, ConfigKey key) =>
        Encode(cluster, key.NamespaceId, key.Group, key.Name);

    /// <summary>将有序字符串数组编码为 JSON 再计算固定长度的键，避免分隔符歧义和过长索引。</summary>
    private static string Encode(params string[] parts) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(parts)));
}
