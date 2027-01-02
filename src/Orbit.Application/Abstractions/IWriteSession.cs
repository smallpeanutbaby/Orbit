using Orbit.Application.Applications;
using Orbit.Application.Configuration;
using Orbit.Application.Runtime;
using Orbit.Domain.Auditing;
using Orbit.Domain.Clusters;
using Orbit.Domain.Configuration;
using Orbit.Domain.Namespaces;
using Orbit.Domain.Naming;

namespace Orbit.Application.Abstractions;

/// <summary>对同一事务内的查询结果执行变更，提交和回滚由存储入口统一处理。</summary>
public interface IWriteSession : IReadSession
{
    /// <summary>仅在写入会话公开添加和更新申请的能力。</summary>
    IReleaseStore ReleaseCommands { get; }

    /// <summary>受命名空间写锁保护的应用资料变更。</summary>
    IApplicationStore ApplicationCommands { get; }

    /// <summary>读取并锁定一批实例，正被其他事务修改的实例要等待。不存在的实例不出现在结果中。</summary>
    Task<List<Instance>> LockInstances(IReadOnlyCollection<InstanceKey> keys);

    /// <summary>只读取并锁定没有被其他事务占用的实例，从不等待。不存在和被占用的实例都不出现在结果中。</summary>
    Task<List<Instance>> LockFreeInstances(IReadOnlyCollection<InstanceKey> keys);

    /// <summary>成批插入新实例，调用方须持有命名空间的写锁并确认这些键没有记录。</summary>
    Task AddInstances(IReadOnlyCollection<Instance> hosts);

    /// <summary>按完整实例键插入或覆盖，包括最近一次心跳时间。</summary>
    Task SaveInstance(Instance host);

    /// <summary>把已经锁定的临时实例标为健康并从现在开始重新计时，不会把较新的心跳时间改早。</summary>
    /// <param name="keys">实例。</param>
    /// <param name="connection">不为空时同时记录实例正在使用的连接。</param>
    Task RenewInstances(IReadOnlyCollection<InstanceKey> keys, string? connection = null);

    /// <summary>读取实例正在使用的连接，没有保持过连接的实例不出现在结果中。</summary>
    Task<Dictionary<InstanceKey, string>> InstanceConnections(IReadOnlyCollection<InstanceKey> keys);

    /// <summary>仅移除指定服务集群和端点的记录。</summary>
    Task RemoveInstances(IReadOnlyCollection<InstanceKey> keys);

    /// <summary>保存或替换一个实例的运维设置，不改动实例本身。</summary>
    Task SaveOverride(InstanceOverride item);

    /// <summary>移除运维设置，不改动实例本身。</summary>
    Task RemoveOverrides(IReadOnlyCollection<InstanceKey> keys);

    /// <summary>保存或替换一个服务的设置。</summary>
    Task SaveServiceSettings(ServiceSettings settings);

    /// <summary>移除服务设置，不影响实例。没有保存过时返回 false。</summary>
    Task<bool> RemoveServiceSettings(ServiceKey service);

    /// <summary>一次取得写入一批配置之前需要核对的状态。调用方须持有命名空间的写锁。</summary>
    Task<ConfigState> ConfigState(string ns, ConfigKey[] keys);

    /// <summary>成批追加发布或删除记录，并按键裁剪超过保留上限的历史。同一批的键不能重复，返回发布后的版本，不含删除的键。</summary>
    Task<List<ConfigVersion>> Append(IReadOnlyCollection<Change> changes, int historyLimit);

    /// <summary>保存配置的说明，空字符串表示移除。</summary>
    Task SaveConfigDescription(ConfigKey key, string description);

    /// <summary>保存显式命名空间或更新描述，即使没有业务数据也保留。</summary>
    Task PutSpace(Space space);

    /// <summary>移除命名空间及其配额、配置历史和已结束的申请，保留审计。调用方负责先核对当前数据是否为空。</summary>
    Task DropSpace(string ns);

    /// <summary>与业务变更一起记录审计，避免仅其中一项提交。</summary>
    Task Audit(string ns, string action, string target, string actor);

    /// <summary>按顺序记录同一空间的多条审计。</summary>
    Task Audit(string ns, IReadOnlyCollection<AuditItem> items);

    /// <summary>登记会话或更新心跳，调用方先校验节点身份。</summary>
    Task SaveNode(Member node);

    /// <summary>只释放指定启动会话，防止旧进程退出时清除继任者的租约。</summary>
    Task ReleaseNode(string nodeId, string sessionId);

    /// <summary>清理过期实例和旧审计。仅单机启动时将 resetEphemeral 设为 true，移除全部临时实例。</summary>
    Task Sweep(bool resetEphemeral);

    /// <summary>保存集群或单个节点的运行设置。</summary>
    Task SaveRuntimeRecord(RuntimeRecord record);

    /// <summary>移除已由应用层确认离线的成员，以及只用于它的运行设置。</summary>
    Task DropNode(string nodeId);

    /// <summary>限额与用量一起更新。解除全部限制后不再维护持久化计数。</summary>
    Task SaveQuota(ConfigQuota quota);
}
