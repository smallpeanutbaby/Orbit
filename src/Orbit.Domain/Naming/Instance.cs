using System.Security.Cryptography;
using System.Text.Json;
using Orbit.Domain.Common;

namespace Orbit.Domain.Naming;

/// <summary>在某次心跳或写入后保存的实例状态，读取时还需要根据数据库时间判断租约。</summary>
public sealed record Instance(
    string NamespaceId,
    string GroupName,
    string ServiceName,
    string ClusterName,
    string Ip,
    int Port,
    double Weight,
    bool Enabled,
    bool Healthy,
    bool Ephemeral,
    Dictionary<string, string> Metadata,
    long LastBeat)
{
    /// <summary>用于管理端的乐观并发校验。相同键和可编辑状态生成相同标记，不代表注册次数。</summary>
    public string StateTag
    {
        get
        {
            // 临时实例的心跳和派生健康状态会自然变化，不能让打开的编辑框每几秒失效。
            // 元数据排序后再比较，使不同进程和数据库返回的字段顺序不影响结果。
            var settings = new
            {
                Key = Identity(),
                Weight,
                Enabled,
                Ephemeral,
                PersistentHealth = !Ephemeral && Healthy,
                Metadata = Metadata.OrderBy(p => p.Key, StringComparer.Ordinal)
            };
            return Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(settings)));
        }
    }

    /// <summary>提取不可局部修改的定位字段，变更端点需要重新注册。</summary>
    public InstanceKey Identity() => new(new(NamespaceId, GroupName, ServiceName), ClusterName, Ip, Port);

    /// <summary>没有被停用，且权重大于零。</summary>
    public bool IsServing => Enabled && Weight > 0;

    /// <summary>返回指定时刻的实例视图，恰好到达过期阈值时返回 null。此方法不修改原记录。</summary>
    public Instance? At(long now, LeasePolicy policy)
    {
        if (!Ephemeral) return this;
        var age = now - LastBeat;
        if (age >= policy.ExpireAfterMs) return null;
        return age >= policy.UnhealthyAfterMs ? this with { Healthy = false } : this;
    }

    /// <summary>根据已有实例合并可选字段。首次注册和覆盖注册传入 null，缺省值采用临时、启用、健康、权重 1。</summary>
    public static Instance Apply(InstanceKey key, Instance? prior, InstancePatch patch, long now)
    {
        var ephemeral = patch.Ephemeral ?? prior?.Ephemeral ?? true;
        var weight = patch.Weight ?? prior?.Weight ?? 1;
        CheckWeight(weight);
        return new(key.Service.NamespaceId, key.Service.GroupName, key.Service.ServiceName,
            key.ClusterName, key.Ip, key.Port, weight, patch.Enabled ?? prior?.Enabled ?? true,
            patch.Healthy ?? prior?.Healthy ?? true, ephemeral, patch.ResolveMetadata(prior, ephemeral),
            // 普通编辑不能替代心跳，只有首次注册或切换持久性时才重新开始计时。
            prior?.Ephemeral == ephemeral ? prior.LastBeat : now);
    }

    internal static void CheckWeight(double weight)
    {
        if (!double.IsFinite(weight) || weight is < 0 or > 10000) throw Fault.Invalid("权重必须在 0 到 10000 之间。");
    }
}
