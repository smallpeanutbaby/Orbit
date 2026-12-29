using System.Text.Json.Serialization;

namespace Orbit;

public sealed class ApiError(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
    public static ApiError Invalid(string message) => new(400, message);
}

public sealed record Settings(string DataDirectory, int UnhealthyAfterMs, int ExpireAfterMs)
{
    public int BeatIntervalMs => Math.Min(5000, UnhealthyAfterMs / 3);
}

public readonly record struct ServiceKey(string NamespaceId, string GroupName, string ServiceName)
{
    public string FullName => $"{GroupName}@@{ServiceName}";
}

public readonly record struct InstanceKey(ServiceKey Service, string ClusterName, string Ip, int Port);

public sealed record Instance(
    string NamespaceId, string GroupName, string ServiceName, string ClusterName, string Ip,
    int Port, double Weight, bool Enabled, bool Healthy, bool Ephemeral,
    Dictionary<string, string> Metadata, long LastBeat)
{
    [JsonIgnore]
    public InstanceKey Key => new(new(NamespaceId, GroupName, ServiceName), ClusterName, Ip, Port);
}

public readonly record struct ConfigKey(string NamespaceId, string Group, string DataId);

public sealed record ConfigVersion(
    string NamespaceId, string Group, string DataId, string Type, string Content,
    long Revision, long ModifiedAt, string Md5)
{
    [JsonIgnore]
    public ConfigKey Key => new(NamespaceId, Group, DataId);
}
