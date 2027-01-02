using Orbit.Domain.Naming;

namespace Orbit.Application.Naming;

/// <summary>一个临时实例正在使用的连接。</summary>
/// <param name="Cluster">服务端集群。</param>
/// <param name="Key">实例。</param>
/// <param name="Id">本次连接的标识，保存在实例的记录中。实例换了连接后，旧的标识随之失效。</param>
public sealed record InstanceConnection(string Cluster, InstanceKey Key, string Id)
{
    /// <summary>日志中显示的实例名称，与审计记录相同。</summary>
    public string Target => Registry.Target(Key);
}
