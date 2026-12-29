namespace Orbit.Domain;

public readonly record struct ServiceKey(string NamespaceId, string GroupName, string ServiceName)
{
    public string FullName => $"{GroupName}@@{ServiceName}";
}
public readonly record struct InstanceKey(ServiceKey Service, string ClusterName, string Ip, int Port);

public sealed record LeasePolicy(int UnhealthyAfterMs, int ExpireAfterMs)
{
    public int BeatIntervalMs => Math.Min(5000, UnhealthyAfterMs / 3);
}

public sealed record Instance(
    string NamespaceId, string GroupName, string ServiceName, string ClusterName, string Ip,
    int Port, double Weight, bool Enabled, bool Healthy, bool Ephemeral,
    Dictionary<string, string> Metadata, long LastBeat)
{
    public InstanceKey Identity() => new(new(NamespaceId, GroupName, ServiceName), ClusterName, Ip, Port);
    public bool IsAvailable() => Enabled && Weight > 0 && Healthy;

    // 租约在读取时判断。即使后台清理延迟，也不会返回过期地址。
    public Instance? At(long now, LeasePolicy policy)
    {
        if (!Ephemeral) return this;
        var age = now - LastBeat;
        if (age >= policy.ExpireAfterMs) return null;
        return age >= policy.UnhealthyAfterMs ? this with { Healthy = false } : this;
    }

    public static Instance Apply(InstanceKey key, Instance? prior, InstancePatch patch, long now)
    {
        var ephemeral = patch.Ephemeral ?? prior?.Ephemeral ?? true;
        var weight = patch.Weight ?? prior?.Weight ?? 1;
        if (!double.IsFinite(weight) || weight is < 0 or > 10000)
            throw Fault.Invalid("权重必须在 0 到 10000 之间。");
        return new(key.Service.NamespaceId, key.Service.GroupName, key.Service.ServiceName,
            key.ClusterName, key.Ip, key.Port, weight, patch.Enabled ?? prior?.Enabled ?? true,
            patch.Healthy ?? prior?.Healthy ?? true, ephemeral, patch.Metadata ?? prior?.Metadata ?? [],
            prior?.Ephemeral == ephemeral ? prior.LastBeat : now);
    }
}

public sealed record InstancePatch(double? Weight, bool? Enabled, bool? Healthy,
    bool? Ephemeral, Dictionary<string, string>? Metadata);
