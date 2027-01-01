using Orbit.Domain.Identity;

namespace Orbit.Application.Identity;

/// <summary>角色和使用它的账号。</summary>
/// <param name="Role">角色。</param>
/// <param name="Accounts">绑定此角色的账号名，包括已停用的账号。</param>
public sealed record RoleMembers(Role Role, string[] Accounts);
