using Orbit.Application.Abstractions;
using Orbit.Domain.Identity;

namespace Orbit.Application.Identity;

/// <summary>身份仓储的查询和原子写入契约。调用边界只传递凭据摘要。</summary>
public interface IIdentityStore
{
    /// <summary>读取指定集群的全部账号资料，不包含令牌摘要。</summary>
    Task<IReadOnlyList<Account>> List(string cluster, CancellationToken ct);

    /// <summary>按账号名读取当前授权与会话版本。</summary>
    Task<Account?> Find(string cluster, string username, CancellationToken ct);

    /// <summary>在当前入口集群内成批查找凭据对应的账号，以摘要为键，找不到的摘要不出现在结果中。</summary>
    Task<IReadOnlyDictionary<string, Account>> Resolve(string cluster, IReadOnlyCollection<string> digests, CancellationToken ct);

    /// <summary>按令牌摘要列出指定集群中持有凭据的账号，供数据库中断时核对身份。</summary>
    Task<IReadOnlyDictionary<string, Account>> Credentials(string cluster, CancellationToken ct);

    /// <summary>成批读取账号的当前版本，不存在的账号不出现在结果中。授权、凭据和启用状态的变更都会产生新版本。</summary>
    Task<IReadOnlyDictionary<string, string>> Versions(string cluster, IReadOnlyCollection<string> usernames, CancellationToken ct);

    /// <summary>
    /// 原子写入账号与审计。期望版本为空时只允许新建，摘要为空时按账号状态保留或撤销凭据。
    /// 返回已写入角色规则的账号，绑定的角色不存在时整个操作失败。
    /// </summary>
    Task<Account> Save(UserScope scope, Account account, string? expectedVersion, string? digest, string action, CancellationToken ct);

    /// <summary>按名称排序列出集群中的自定义角色。</summary>
    Task<IReadOnlyList<Role>> Roles(string cluster, CancellationToken ct);

    /// <summary>
    /// 原子写入角色与审计。期望版本为空时只允许新建。修改时同一事务内更新所有绑定账号的规则和版本。
    /// </summary>
    Task SaveRole(UserScope scope, Role role, string? expectedVersion, CancellationToken ct);

    /// <summary>删除没有账号使用的角色。</summary>
    Task DropRole(UserScope scope, string name, string expectedVersion, CancellationToken ct);
}
