using Orbit.Application.Runtime;
using Orbit.Domain.Auditing;
using Orbit.Domain.Clusters;
using Orbit.Domain.Namespaces;

namespace Orbit.Application.Abstractions;

/// <summary>提供节点、命名空间以及近期审计查询。</summary>
public interface IOperationsQueries
{
    /// <summary>查当前目标数据库的写入身份。未启用共识返回空。</summary>
    Task<Orbit.Domain.Clusters.WriteFence?> Fence();

    /// <summary>默认只读当前集群，跨集群汇总需在调用前完成授权。</summary>
    Task<List<Member>> Nodes(bool allClusters = false);

    /// <summary>合并显式空间和当前业务数据隐含的空间。</summary>
    Task<List<Space>> Spaces();

    /// <summary>按事件编号倒序取该命名空间近期变更。</summary>
    Task<List<AuditEntry>> Events(string ns);

    /// <summary>
    /// 读取各命名空间最新的审计编号，作为判断是否有新提交的变更位置。没有记录的空间不出现在结果中。
    /// 实例、配置和灰度的变更都与审计同事务提交，且编号按提交顺序递增。心跳不改变该位置。
    /// </summary>
    Task<Dictionary<string, long>> ChangeCursors(string[] namespaces);

    /// <summary>读取各命名空间中编号大于 after 的第一次提交时间，用来计算推送延迟。没有新提交的空间不出现在结果中。</summary>
    Task<Dictionary<string, long>> FirstChanges(string[] namespaces, long after);

    /// <summary>读取各命名空间的最后一次变更。没有变更的空间不出现在结果中。</summary>
    Task<Dictionary<string, ChangeMark>> LastChanges(string[] namespaces);

    /// <summary>
    /// 读取各命名空间在指定变更之后的变更，用来判断哪些内容需要重新读取。
    /// 指定的变更已经不存在或内容不同时对应空值，说明数据库换成了另一份数据。时间为零表示只给出起始编号，不核对内容。
    /// </summary>
    Task<Dictionary<string, List<CommittedChange>?>> ChangesSince(IReadOnlyDictionary<string, ChangeMark> marks);

    /// <summary>读取编号大于 after、时间晚于 since 的变更，返回每个审计目标最近一次变更的时间。</summary>
    Task<Dictionary<string, long>> ChangeTimes(string ns, long after, long since);

    /// <summary>检查应用、未过期实例、当前配置和活动申请，历史与审计不阻止删除空间。</summary>
    Task<bool> ContainsData(string ns);

    /// <summary>按主键查找成员，续约路径不扫描其他节点。</summary>
    Task<Member?> Node(string nodeId);

    /// <summary>读取运行中修改的设置。</summary>
    /// <param name="nodeId">只读取集群和此节点的设置，省略时读取全部。</param>
    Task<List<RuntimeRecord>> RuntimeRecords(string? nodeId = null);

    /// <summary>取比游标更早的审计记录。没有游标时从最新事件开始。</summary>
    Task<List<AuditEntry>> AuditPage(string ns, long? before, int limit);
}
