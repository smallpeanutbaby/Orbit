using Orbit.Domain.Common;

namespace Orbit.Domain.Identity;

/// <summary>一组可以重复使用的授权。账号绑定角色后获得其中全部规则，修改角色会同时改变所有绑定账号的权限。</summary>
/// <param name="Name">角色名，创建后不能修改。</param>
/// <param name="Description">用途说明，没有填写时为空字符串。</param>
/// <param name="Grants">授权规则。</param>
/// <param name="Version">并发标识，每次修改都会更换。</param>
public sealed record Role(string Name, string Description, IReadOnlyList<ResourceGrant> Grants, string Version)
{
    /// <summary>一个账号最多绑定的角色数。</summary>
    public const int MaxPerAccount = 16;

    /// <summary>规则与账号名相同，不能使用部署角色名，避免与固定的 admin、writer、reader 混淆。</summary>
    public static void ValidateName(string? name)
    {
        if (!Account.IsValidName(name))
            throw Fault.Invalid("角色名须以小写字母或数字开头，限 1 到 64 个小写字母、数字、点、下划线或连字符，不能使用部署角色名。");
    }

    /// <summary>新建角色，至少要有一条授权。</summary>
    public static Role Create(string name, string? description, IReadOnlyList<ResourceGrant>? grants)
    {
        ValidateName(name);
        return new Role(name, "", [], "").Edit(description, grants);
    }

    /// <summary>整体替换说明和授权。</summary>
    public Role Edit(string? description, IReadOnlyList<ResourceGrant>? grants)
    {
        var text = (description ?? "").Trim();
        if (text.Length > 400 || text.Contains('\0')) throw Fault.Invalid("角色说明最长 400 个字符，不能包含空字符。");
        return this with { Description = text, Grants = Permissions.Scoped(grants).Grants, Version = Guid.NewGuid().ToString("N") };
    }
}
