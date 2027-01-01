using Orbit.Domain.Configuration;
using Orbit.Domain.Naming;

namespace Orbit.Domain.Streaming;

/// <summary>
/// 订阅的唯一目标。资源类型参与比较，避免同名服务与配置共享状态。
/// IsPattern 为真时 Name 是匹配模式，一个目标对应分组内全部符合的名称。名称本身也可能含有星号，因此不能只看内容。
/// </summary>
public readonly record struct StreamTarget(string NamespaceId, string Group, string Kind, string Name, bool IsPattern = false)
{
    /// <summary>服务目标的类型，也是推送事件名。</summary>
    public const string ServiceKind = "service";

    /// <summary>配置目标的类型，也是推送事件名。</summary>
    public const string ConfigKind = "config";

    /// <summary>由已授权的服务标识创建目标。</summary>
    public static StreamTarget Service(ServiceKey key) => new(key.NamespaceId, key.GroupName, ServiceKind, key.ServiceName);

    /// <summary>由已授权的配置标识创建目标。</summary>
    public static StreamTarget Config(ConfigKey key) => new(key.NamespaceId, key.Group, ConfigKind, key.Name);
}
