namespace Orbit.Client.Applications;

/// <summary>应用绑定的服务账号及其当前凭据状态，不包含令牌。</summary>
public sealed record LinkedAccount(string Username, bool Enabled, bool HasCredential);
