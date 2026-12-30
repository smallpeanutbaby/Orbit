using Orbit.Domain.Common;

namespace Orbit.Domain.Identity;

/// <summary>
/// 个人或服务账号的公开资料。版本同时作为并发标识和会话代次，任何变更都会使旧会话失效。
/// 不在此模型中保存令牌或摘要。
/// </summary>
public sealed record Account(string Username, string Kind, bool Enabled, IReadOnlyList<ResourceGrant> Grants,
    string Version, bool HasCredential)
{
    /// <summary>保留部署角色名，账号使用稳定的小写标识，避免不同数据库的排序规则引起歧义。</summary>
    public static void ValidateName(string? username)
    {
        static bool LetterOrDigit(char c) => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c);
        if (username is not { Length: >= 1 and <= 64 } || !LetterOrDigit(username[0]) ||
            username.Any(c => !LetterOrDigit(c) && c is not ('-' or '_' or '.')) ||
            username is "admin" or "writer" or "reader")
            throw Fault.Invalid("账号须以小写字母或数字开头，限 1 到 64 个小写字母、数字、点、下划线或连字符，不能使用部署角色名。");
    }

    /// <summary>新建账号时固定类型并签发首份凭据，之后的授权编辑不允许转换账号类型。</summary>
    public static Account Create(string username, string kind, IReadOnlyList<ResourceGrant> grants)
    {
        ValidateName(username);
        if (kind is not ("person" or "service")) throw Fault.Invalid("kind 须为 person 或 service。");
        return new(username, kind, true, Permissions.Scoped(grants).Grants, NewVersion(), true);
    }

    /// <summary>禁用时销毁凭据。重新启用后需显式轮换，防止旧令牌恢复效力。</summary>
    public Account Edit(bool enabled, IReadOnlyList<ResourceGrant> grants) =>
        this with { Enabled = enabled, Grants = Permissions.Scoped(grants).Grants,
            HasCredential = enabled && HasCredential, Version = NewVersion() };

    /// <summary>轮换或撤销当前凭据，同时终止所有已有会话。</summary>
    public Account ChangeCredential(bool issue)
    {
        if (issue && !Enabled) throw new Fault(ErrorCode.AccountDisabled, "请先启用账号，再轮换凭据。");
        return this with { HasCredential = issue, Version = NewVersion() };
    }

    /// <summary>只有个人账号可建立控制台会话，服务账号只能通过请求头访问。</summary>
    public bool CanAuthenticate(bool browser) => Enabled && HasCredential && (!browser || Kind == "person");

    private static string NewVersion() => Guid.NewGuid().ToString("N");
}
