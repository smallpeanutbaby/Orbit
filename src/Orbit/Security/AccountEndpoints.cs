using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;

namespace Orbit.Security;

/// <summary>注册控制台登录相关服务，提供登录和退出接口。</summary>
public static class AccountEndpoints
{
    private const string Scheme = CookieAuthenticationDefaults.AuthenticationScheme;

    /// <summary>按服务端集群划分票据用途，配置固定会话期限和每个来源地址的登录限流。</summary>
    public static void AddOrbitLogin(this IServiceCollection services, ServerOptions settings)
    {
        var keys = services.AddDataProtection().SetApplicationName("Orbit." + settings.Server.ClusterId);
        // 同集群节点需要相同的应用名、角色配置和密钥目录才能共用登录状态。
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

    /// <summary>登录时只将角色写入票据，注销时清除当前浏览器中的票据。</summary>
    public static void MapAccounts(this RouteGroupBuilder api, Access access)
    {
        api.MapPost("/session", async (HttpContext ctx) =>
        {
            if (!access.Enabled) throw new ApiError(400, "本地模式无需登录。");
            var login = await ctx.Request.Body<LoginRequest>();
            var role = access.Resolve(login.Password ?? "");
            if (role is null || role != login.Username) throw new ApiError(401, "账号或口令不正确。");
            var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, role)], Scheme));
            await ctx.SignInAsync(Scheme, principal);
            return Results.Ok(new { username = role, role });
        }).WithMetadata(new PublicOperation()).RequireRateLimiting("login");

        api.MapDelete("/session", async (HttpContext ctx) =>
        {
            await ctx.SignOutAsync(Scheme);
            return Results.NoContent();
        }).WithMetadata(new PublicOperation());
    }
}
