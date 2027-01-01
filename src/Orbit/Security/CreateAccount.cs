using Orbit.Domain.Identity;

namespace Orbit.Security;

/// <summary>账号创建只接收身份类型、授权和角色，凭据和版本均由服务端生成。绑定角色时可以不写授权。</summary>
internal sealed record CreateAccount(string Username, string Kind, ResourceGrant[]? Grants = null, string[]? Roles = null);
