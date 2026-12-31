using Orbit.Domain.Identity;

namespace Orbit.Security;

/// <summary>替换授权时须显式提交启用状态，避免缺失 enabled 导致账号意外被禁用。省略 roles 时保留原来的角色。</summary>
internal sealed record EditAccount(string Version, bool? Enabled, ResourceGrant[]? Grants = null, string[]? Roles = null);
