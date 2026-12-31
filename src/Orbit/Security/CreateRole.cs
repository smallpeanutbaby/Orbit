using Orbit.Domain.Identity;

namespace Orbit.Security;

/// <summary>新建角色，名称创建后不能修改。</summary>
internal sealed record CreateRole(string Name, ResourceGrant[]? Grants, string? Description = null);
