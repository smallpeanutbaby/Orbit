using System.Security.Cryptography;
using System.Text;
using Orbit.Domain.Identity;

namespace Orbit.Security;

/// <summary>按部署配置解析固定角色，保留启用的账号映射，不将凭据传入业务层。</summary>
public sealed class Access
{
    private readonly Dictionary<string, byte[]> _tokens = new(StringComparer.Ordinal);

    /// <summary>没有配置令牌时仅支持默认的本机模式。</summary>
    public bool Enabled => _tokens.Count > 0;

    /// <summary>启动时验证令牌长度、唯一性以及管理员账号是否存在。</summary>
    public Access(IConfigurationSection section)
    {
        foreach (var role in new[] { "Admin", "Writer", "Reader" })
        {
            if (section[role + "Token"] is not { Length: > 0 } secret) continue;
            if (secret.Length is < 24 or > 512 || secret.Any(c => !char.IsAscii(c) || char.IsWhiteSpace(c) || char.IsControl(c)))
                throw new InvalidOperationException("角色令牌须为 24 到 512 个非空白 ASCII 字符。");
            if (Resolve(secret) is not null) throw new InvalidOperationException("不同角色须配置独立的令牌。");
            _tokens[role.ToLowerInvariant()] = Encoding.UTF8.GetBytes(secret);
        }
        if (Enabled && !_tokens.ContainsKey("admin")) throw new InvalidOperationException("须同时配置管理员令牌。");
    }

    /// <summary>把匹配的令牌映射到角色，无法识别时返回 null。</summary>
    public string? Resolve(string token)
    {
        var bytes = Encoding.UTF8.GetBytes(token);
        foreach (var (role, expected) in _tokens)
            if (CryptographicOperations.FixedTimeEquals(bytes, expected)) return role;
        return null;
    }

    /// <summary>部署令牌轮换后，旧令牌签出的控制台票据也应失效。</summary>
    internal AuthenticatedAccount? BuiltIn(string role) => _tokens.TryGetValue(role, out var secret)
        ? new(role, Permissions.BuiltIn(role), Convert.ToHexStringLower(SHA256.HashData(secret))) : null;
}
