namespace Orbit.Domain.Configuration;

/// <summary>服务端集群内的配置标识，由命名空间、分组和配置键组成。</summary>
public readonly record struct ConfigKey(string NamespaceId, string Group, string Name);
