using Orbit.Domain.Identity;

namespace Orbit.Security;

/// <summary>账号创建只接收身份类型与授权，凭据和版本均由服务端生成。</summary>
internal sealed record CreateAccount(string Username, string Kind, ResourceGrant[] Grants);
