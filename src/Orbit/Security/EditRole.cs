using Orbit.Domain.Identity;

namespace Orbit.Security;

/// <summary>整体替换角色的说明和授权，须提交读取到的版本。</summary>
internal sealed record EditRole(string Version, ResourceGrant[]? Grants, string? Description = null);
