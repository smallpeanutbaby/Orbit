namespace Orbit.Application.Applications;

/// <summary>供管理员检查绑定状态的服务账号摘要，不返回授权规则、令牌或凭据摘要。</summary>
public sealed record AccountLink(string Username, bool Enabled, bool HasCredential);
