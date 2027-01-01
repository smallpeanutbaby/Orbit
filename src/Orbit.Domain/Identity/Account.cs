using Orbit.Domain.Common;

namespace Orbit.Domain.Identity;

/// <summary>
/// 个人或服务账号的公开资料。版本同时作为并发标识和会话代次，任何变更都会使旧会话失效。
/// 不在此模型中保存令牌或摘要。
/// </summary>
/// <param name="Username">账号名。</param>
/// <param name="Kind">person 或 service。</param>
/// <param name="Enabled">是否启用。</param>
/// <param name="Grants">直接授予账号的规则，绑定了角色时可以为空。</param>
/// <param name="Version">当前版本。</param>
/// <param name="HasCredential">是否持有有效凭据。</param>
/// <param name="Roles">绑定的角色名。</param>
/// <param name="RoleGrants">绑定的角色当前包含的规则。随账号保存，核对权限时不必再查询角色，修改角色时一并更新。</param>
public sealed record Account(string Username, string Kind, bool Enabled, IReadOnlyList<ResourceGrant> Grants,
    string Version, bool HasCredential, IReadOnlyList<string>? Roles = null, IReadOnlyList<ResourceGrant>? RoleGrants = null)
{
    /// <summary>绑定的角色名。没有角色的旧账号为空列表。</summary>
    public IReadOnlyList<string> Roles { get; init; } = Roles ?? [];

    /// <summary>角色带来的规则，与 Grants 取并集。</summary>
    public IReadOnlyList<ResourceGrant> RoleGrants { get; init; } = RoleGrants ?? [];

    /// <summary>账号实际拥有的权限。</summary>
    public Permissions Effective() => Permissions.Combine(Grants, RoleGrants);

    /// <summary>保留部署角色名，账号使用稳定的小写标识，避免不同数据库的排序规则引起歧义。</summary>
    public static void ValidateName(string? username)
    {
        if (!IsValidName(username))
            throw Fault.Invalid("账号须以小写字母或数字开头，限 1 到 64 个小写字母、数字、点、下划线或连字符，不能使用部署角色名。");
    }

    internal static bool IsValidName(string? name)
    {
        static bool LetterOrDigit(char c) => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c);
        return name is { Length: >= 1 and <= 64 } && LetterOrDigit(name[0]) &&
            name.All(c => LetterOrDigit(c) || c is '-' or '_' or '.') && name is not ("admin" or "writer" or "reader");
    }

    /// <summary>新建账号时固定类型并签发首份凭据，之后的授权编辑不允许转换账号类型。</summary>
    public static Account Create(string username, string kind, IReadOnlyList<ResourceGrant>? grants, IReadOnlyList<string>? roles = null)
    {
        ValidateName(username);
        if (kind is not ("person" or "service")) throw Fault.Invalid("kind 须为 person 或 service。");
        return new Account(username, kind, true, [], "", true).Edit(true, grants, roles ?? []);
    }

    /// <summary>禁用时销毁凭据。重新启用后需显式轮换，防止旧令牌恢复效力。</summary>
    /// <param name="enabled">是否启用。</param>
    /// <param name="grants">直接授予的规则，绑定了角色时可以为空。</param>
    /// <param name="roles">绑定的角色，为空时保留原来的角色。</param>
    public Account Edit(bool enabled, IReadOnlyList<ResourceGrant>? grants, IReadOnlyList<string>? roles = null)
    {
        string[] names = [.. roles ?? Roles];
        if (names.Length > Role.MaxPerAccount || names.Distinct().Count() != names.Length)
            throw Fault.Invalid($"一个账号最多绑定 {Role.MaxPerAccount} 个角色，不能重复。");
        foreach (var name in names) Role.ValidateName(name);
        return this with
        {
            Enabled = enabled, Roles = names, RoleGrants = [],
            Grants = names.Length > 0 && grants is not { Count: > 0 } ? [] : Permissions.Scoped(grants).Grants,
            HasCredential = enabled && HasCredential, Version = NewVersion()
        };
    }

    /// <summary>写入账号绑定的角色当前包含的规则。</summary>
    /// <param name="roles">集群中的全部角色，按名称索引。</param>
    public Account Resolve(IReadOnlyDictionary<string, Role> roles)
    {
        var granted = new List<ResourceGrant>();
        foreach (var name in Roles)
            granted.AddRange((roles.GetValueOrDefault(name) ?? throw new Fault(ErrorCode.RoleNotFound, $"角色 {name} 不存在。")).Grants);
        var rules = granted.Distinct().ToArray();
        if (Grants.Count + rules.Length > Permissions.MaxCombined)
            throw Fault.Invalid($"账号 {Username} 的授权和角色合计不能超过 {Permissions.MaxCombined} 条规则。");
        return this with { RoleGrants = rules };
    }

    /// <summary>角色变更后更新规则并更换版本，已有会话和长连接会重新核对权限。</summary>
    public Account Refresh(IReadOnlyDictionary<string, Role> roles) => Resolve(roles) with { Version = NewVersion() };

    /// <summary>轮换或撤销当前凭据，同时终止所有已有会话。</summary>
    public Account ChangeCredential(bool issue)
    {
        if (issue && !Enabled) throw new Fault(ErrorCode.AccountDisabled, "请先启用账号，再更换密码。");
        return this with { HasCredential = issue, Version = NewVersion() };
    }

    /// <summary>只有个人账号可建立控制台会话，服务账号只能通过请求头访问。</summary>
    public bool CanAuthenticate(bool browser) => Enabled && HasCredential && (!browser || Kind == "person");

    private static string NewVersion() => Guid.NewGuid().ToString("N");
}
