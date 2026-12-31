using System.Security.Cryptography;
using System.Text;
using Orbit.Application.Abstractions;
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
            ? await mirror.Account(digest, limit => store.Resolve(cluster, digest, limit), ct)
            : await store.Resolve(cluster, digest, ct);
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
        IReadOnlyList<ResourceGrant> grants, CancellationToken ct) =>
        Issue(scope, Account.Create(username, kind, grants), null, "account.create", ct);

    /// <summary>整体替换授权并更新启用状态。旧浏览器票据始终作废。</summary>
    public async Task<Account> Edit(UserScope scope, string username, string version, bool enabled,
        IReadOnlyList<ResourceGrant> grants, CancellationToken ct)
    {
        var account = (await Current(scope, username, version, ct)).Edit(enabled, grants);
        await store.Save(scope, account, version, null, enabled ? "account.update" : "account.disable", ct);
        return account;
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
        await store.Save(scope, account, version, null, "account.revoke", ct);
        return account;
    }

    private async Task<IssuedCredential> Issue(UserScope scope, Account account, string? previous, string action, CancellationToken ct)
    {
        var token = Prefix + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        await store.Save(scope, account, previous, Digest(token), action, ct);
        return new(account, token);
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
