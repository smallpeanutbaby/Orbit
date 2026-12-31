using Orbit.Client.Http;

namespace Orbit.Client.Configuration;

/// <summary>在指定命名空间和分组下唯一定位一项配置，所有值传入原文。</summary>
/// <param name="Key">配置键名。</param>
/// <param name="NamespaceId">命名空间，默认为 public。</param>
/// <param name="Group">配置分组，默认为 DEFAULT_GROUP。</param>
public sealed record ConfigKey(string Key, string NamespaceId = "public", string Group = "DEFAULT_GROUP")
{
    internal void Validate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(Key);
        ArgumentException.ThrowIfNullOrWhiteSpace(NamespaceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(Group);
    }

    internal string Query(string path, long? expectedRevision = null, string? clientId = null, string? labels = null)
    {
        Validate();
        return ApiRoute.Query(path, ("namespaceId", NamespaceId), ("group", Group), ("key", Key),
            ("expectedRevision", expectedRevision), ("clientId", clientId), ("labels", labels));
    }
}
