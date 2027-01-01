using System.Security.Cryptography;
using System.Text;
using Orbit.Application.Abstractions;
using Orbit.Application.Merging;
using Orbit.Application.Outage;
using Orbit.Domain.Common;
using Orbit.Domain.Identity;

namespace Orbit.Application.Identity;

/// <summary>
/// 协调管理员的账号生命周期操作与每次请求的身份查询。认证只使用入口集群，
/// 跨集群管理需要通过管理员授权后再指定目标。
/// </summary>
public sealed class IdentityService(IIdentityStore store, OutageMirror? mirror = null)
{
    // 令牌由系统生成 256 位随机数，摘要仅用于索引查找，不接受用户自选口令。
    private const string Prefix = "orb_";
    // 大量实例共用账号续约时，同时到达的请求共用一次查询。查询都在请求到达之后开始，撤销和改权限仍然立即生效。
    private const int BatchLimit = 500;
    private readonly MergedCalls<string, string, Account> _lookups = new(async (cluster, digests, ct) =>
    {
        var found = await store.Resolve(cluster, [.. digests.Distinct()], ct);
        return [.. digests.Select(digest => new Outcome<Account>(found.GetValueOrDefault(digest), null))];
    }, BatchLimit);

    private static string Digest(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    /// <summary>按入口集群和令牌查找已启用账号，浏览器登录还需验证账号类型。</summary>
    /// <param name="cluster">入口集群。</param>
    /// <param name="token">请求携带的完整令牌。</param>
    /// <param name="browser">是否用于登录控制台。</param>
    /// <param name="ct">随请求取消。</param>
    /// <param name="duringOutage">数据库不可用时是否允许以内存副本核对，只用于读取配置。</param>
    public async Task<Account?> Authenticate(string cluster, string token, bool browser, CancellationToken ct, bool duringOutage = false)
    {
        if (token.Length != Prefix.Length + 64 || !token.StartsWith(Prefix, StringComparison.Ordinal)) return null;
        var digest = Digest(token);
        var account = duringOutage && mirror is not null
            ? await mirror.Account(digest, limit => _lookups.Run(cluster, digest, limit), ct)
            : await _lookups.Run(cluster, digest, ct);
        return account?.CanAuthenticate(browser) == true ? account : null;
    }

    /// <summary>请求时从共享数据库核对会话版本，其他节点修改授权后无需等待缓存过期。</summary>
    public async Task<Account?> Resume(string cluster, string username, string version, CancellationToken ct)
    {
        var account = await store.Find(cluster, username, ct);
        return account?.CanAuthenticate(true) == true && account.Version == version ? account : null;
    }

    /// <summary>列出管理员当前选中集群内的个人和服务账号。</summary>
    public Task<IReadOnlyList<Account>> List(UserScope scope, CancellationToken ct) => store.List(scope.ClusterId, ct);

    /// <summary>新建账号并签发一次性展示的令牌，重复用户名返回冲突。</summary>
    public Task<IssuedCredential> Create(UserScope scope, string username, string kind,
        IReadOnlyList<ResourceGrant>? grants, IReadOnlyList<string>? roles, CancellationToken ct) =>
        Issue(scope, Account.Create(username, kind, grants, roles), null, "account.create", ct);

    /// <summary>整体替换授权并更新启用状态，省略角色时保留原来的角色。旧浏览器票据始终作废。</summary>
    public async Task<Account> Edit(UserScope scope, string username, string version, bool enabled,
        IReadOnlyList<ResourceGrant>? grants, IReadOnlyList<string>? roles, CancellationToken ct)
    {
        var account = (await Current(scope, username, version, ct)).Edit(enabled, grants, roles);
        return await store.Save(scope, account, version, null, enabled ? "account.update" : "account.disable", ct);
    }

    /// <summary>撤销所有旧凭据并为已启用的账号签发新令牌。</summary>
    public async Task<IssuedCredential> Rotate(UserScope scope, string username, string version, CancellationToken ct)
    {
        var account = (await Current(scope, username, version, ct)).ChangeCredential(true);
        return await Issue(scope, account, version, "account.rotate", ct);
    }

    /// <summary>撤销所有令牌及浏览器会话，保留账号和授权以供日后重新签发。</summary>
    public async Task<Account> Revoke(UserScope scope, string username, string version, CancellationToken ct)
    {
        var account = (await Current(scope, username, version, ct)).ChangeCredential(false);
        return await store.Save(scope, account, version, null, "account.revoke", ct);
    }

    /// <summary>列出自定义角色，以及绑定每个角色的账号。</summary>
    public async Task<RoleMembers[]> Roles(UserScope scope, CancellationToken ct)
    {
        var roles = await store.Roles(scope.ClusterId, ct);
        var members = (await store.List(scope.ClusterId, ct))
            .SelectMany(account => account.Roles.Select(name => (name, account.Username))).ToLookup(pair => pair.name, pair => pair.Username);
        return [.. roles.Select(role => new RoleMembers(role, [.. members[role.Name]]))];
    }

    /// <summary>新建角色，重名时返回冲突。</summary>
    public async Task<Role> CreateRole(UserScope scope, string name, string? description, IReadOnlyList<ResourceGrant>? grants,
        CancellationToken ct)
    {
        var role = Role.Create(name, description, grants);
        await store.SaveRole(scope, role, null, ct);
        return role;
    }

    /// <summary>整体替换角色的说明和授权，绑定账号的权限立即随之改变。</summary>
    public async Task<Role> EditRole(UserScope scope, string name, string version, string? description,
        IReadOnlyList<ResourceGrant>? grants, CancellationToken ct)
    {
        CheckRole(name, version);
        var current = (await store.Roles(scope.ClusterId, ct)).FirstOrDefault(role => role.Name == name)
            ?? throw new Fault(ErrorCode.RoleNotFound, "角色不存在。");
        if (current.Version != version) throw new Fault(ErrorCode.RoleChanged, "角色已更新，请刷新后再操作。");
        var role = current.Edit(description, grants);
        await store.SaveRole(scope, role, version, ct);
        return role;
    }

    /// <summary>删除角色。仍有账号使用时拒绝，避免账号在不知情时失去权限。</summary>
    public Task DropRole(UserScope scope, string name, string version, CancellationToken ct)
    {
        CheckRole(name, version);
        return store.DropRole(scope, name, version, ct);
    }

    private static void CheckRole(string name, string version)
    {
        Role.ValidateName(name);
        if (!Guid.TryParseExact(version, "N", out _)) throw Fault.Invalid("须提交角色当前的 version。");
    }

    private async Task<IssuedCredential> Issue(UserScope scope, Account account, string? previous, string action, CancellationToken ct)
    {
        var token = Prefix + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        return new(await store.Save(scope, account, previous, Digest(token), action, ct), token);
    }

    // 先返回易懂的版本错误，再由仓储在实际写入时执行同一条件，避免并发改动被覆盖。
    private async Task<Account> Current(UserScope scope, string username, string version, CancellationToken ct)
    {
        Account.ValidateName(username);
        if (!Guid.TryParseExact(version, "N", out _)) throw Fault.Invalid("须提交账号当前的 version。");
        var account = await store.Find(scope.ClusterId, username, ct) ?? throw new Fault(ErrorCode.AccountNotFound, "账号不存在。");
        if (account.Version != version) throw new Fault(ErrorCode.AccountChanged, "账号已更新，请刷新后再操作。");
        return account;
    }
}
