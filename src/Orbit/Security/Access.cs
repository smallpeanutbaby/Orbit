using System.Security.Cryptography;
using System.Text;
using Orbit.Domain.Identity;

namespace Orbit.Security;

/// <summary>按部署配置解析固定角色，保留启用的账号映射，不将凭据传入业务层。</summary>
public sealed class Access
{
    private readonly Dictionary<string, byte[]> _tokens = new(StringComparer.Ordinal);

    /// <summary>默认启用认证。只有明确设置 AllowAnonymous 时才允许本机请求免登录。</summary>
    public bool Enabled { get; }

    /// <summary>启用了认证但没有配置管理员密码，接受请求前须先由 <see cref="AdminPassword"/> 补上。</summary>
    internal bool NeedsAdminPassword => Enabled && _tokens.Count == 0;

    /// <summary>启动时验证令牌长度、唯一性以及管理员账号是否存在。</summary>
    public Access(IConfigurationSection section)
    {
        foreach (var role in new[] { "Admin", "Writer", "Reader" })
        {
            if (section[role + "Token"] is not { Length: > 0 } secret) continue;
            if (!IsValid(secret)) throw new InvalidOperationException("角色令牌须为 24 到 512 个非空白 ASCII 字符。");
            if (Resolve(secret) is not null) throw new InvalidOperationException("不同角色须配置独立的令牌。");
            _tokens[role.ToLowerInvariant()] = Encoding.UTF8.GetBytes(secret);
        }
        if (_tokens.Count > 0 && !_tokens.ContainsKey("admin")) throw new InvalidOperationException("须同时配置管理员令牌。");
        Enabled = !section.GetValue("AllowAnonymous", false);
        if (!Enabled && _tokens.Count > 0)
            throw new InvalidOperationException("Orbit__AllowAnonymous=true 会关闭认证，不能同时设置角色令牌。");
    }

    /// <summary>令牌只接受可以放进请求头的字符，长度下限用于防止猜测。</summary>
    internal static bool IsValid(string secret) => secret.Length is >= 24 and <= 512 &&
        secret.All(c => char.IsAscii(c) && !char.IsWhiteSpace(c) && !char.IsControl(c));

    /// <summary>使用自动生成的管理员密码。只在开始接受请求之前调用。</summary>
    internal void UseAdminPassword(string password) => _tokens["admin"] = Encoding.UTF8.GetBytes(password);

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
