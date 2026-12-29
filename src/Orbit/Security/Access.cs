using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Threading.RateLimiting;

namespace Orbit.Security;

public sealed class AdminOnly;
public sealed class ReadOperation;
public sealed class PublicOperation;

public sealed class Access
{
    private readonly Dictionary<string, byte[]> _tokens = new(StringComparer.Ordinal);
    public bool Enabled => _tokens.Count > 0;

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

    public string? Resolve(string token)
    {
        var bytes = Encoding.UTF8.GetBytes(token);
        foreach (var (role, expected) in _tokens)
            if (CryptographicOperations.FixedTimeEquals(bytes, expected)) return role;
        return null;
    }

    public bool Active(string? role) => role is not null && _tokens.ContainsKey(role);
}

public static class AccountEndpoints
{
    private const string Scheme = CookieAuthenticationDefaults.AuthenticationScheme;
    public static void AddOrbitLogin(this IServiceCollection services, ServerOptions settings)
    {
        var keys = services.AddDataProtection().SetApplicationName("Orbit." + settings.Server.ClusterId);
        if (settings.KeyDirectory is { } path)
            keys.PersistKeysToFileSystem(Directory.CreateDirectory(path));
        else keys.UseEphemeralDataProtectionProvider();

        services.AddAuthentication(Scheme).AddCookie(o =>
        {
            o.Cookie.Name = "orbit." + settings.Server.ClusterId;
            o.Cookie.HttpOnly = true;
            o.Cookie.SameSite = SameSiteMode.Strict;
            o.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
            o.ExpireTimeSpan = TimeSpan.FromHours(4);
            o.SlidingExpiration = false;
        });
        services.AddRateLimiter(limit =>
        {
            limit.RejectionStatusCode = 429;
            limit.AddPolicy("login", context => RateLimitPartition.GetFixedWindowLimiter(
                context.Connection.RemoteIpAddress?.ToString() ?? "local",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 12, Window = TimeSpan.FromMinutes(1) }));
        });
    }

    public static void MapAccounts(this WebApplication app, Access access)
    {
        app.MapPost("/api/login", async (HttpContext ctx) =>
        {
            if (!access.Enabled) throw new ApiError(400, "本地模式无需登录。");
            if (!ctx.Request.HasFormContentType) throw new ApiError(415, "请使用登录表单。");
            var form = await ctx.Request.ReadFormAsync(ctx.RequestAborted);
            var role = access.Resolve(form["password"].ToString());
            if (role is null || role != form["username"].ToString()) throw new ApiError(401, "账号或口令不正确。");
            var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, role)], Scheme));
            await ctx.SignInAsync(Scheme, principal);
            return Results.Json(new { username = role, role });
        }).WithMetadata(new PublicOperation()).RequireRateLimiting("login");

        app.MapPost("/api/logout", async (HttpContext ctx) =>
        {
            await ctx.SignOutAsync(Scheme);
            return Results.Text("true");
        }).WithMetadata(new PublicOperation());
    }
}
