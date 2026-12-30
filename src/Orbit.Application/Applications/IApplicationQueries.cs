using Orbit.Domain.Applications;
using Orbit.Domain.Configuration;
using Orbit.Domain.Naming;

namespace Orbit.Application.Applications;

/// <summary>在一个事务内按应用声明的资源键批量装配详情。调用者负责先过滤授权。</summary>
public interface IApplicationQueries
{
    /// <summary>按编码排序获取空间的应用资料，不读取配置内容或运行实例。</summary>
    Task<List<ManagedApplication>> List(string ns);

    /// <summary>只返回给定用户名中的服务账号状态，个人账号不允许绑定。</summary>
    Task<List<AccountLink>> Accounts(IReadOnlyList<string> usernames);

    /// <summary>按分组和服务名联合匹配，调用方在会话时钟下判断过期。</summary>
    Task<List<Instance>> Instances(string ns, IReadOnlyList<ServiceLink> services);

    /// <summary>只查询关联且可见的稳定版本元数据。</summary>
    Task<List<ConfigMetadata>> Configs(string ns, IReadOnlyList<ConfigLink> configs);

    /// <summary>按关联键筛选后再取最近 50 条审批摘要，仅读取有正文权限的键。</summary>
    Task<List<ReleaseSummary>> Releases(string ns, IReadOnlyList<ConfigLink> configs);
}
