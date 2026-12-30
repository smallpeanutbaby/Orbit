using Orbit.Domain.Configuration;
using Orbit.Domain.Naming;

namespace Orbit.Domain.Streaming;

/// <summary>订阅的唯一目标。资源类型参与比较，避免同名服务与配置共享状态。</summary>
public readonly record struct StreamTarget(string NamespaceId, string Group, string Kind, string Name)
{
    /// <summary>由已授权的服务标识创建目标。</summary>
    public static StreamTarget Service(ServiceKey key) => new(key.NamespaceId, key.GroupName, "service", key.ServiceName);

    /// <summary>由已授权的配置标识创建目标。</summary>
    public static StreamTarget Config(ConfigKey key) => new(key.NamespaceId, key.Group, "config", key.Name);
}
