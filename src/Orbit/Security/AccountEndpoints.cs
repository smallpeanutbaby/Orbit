using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Orbit.Application.Identity;
using Orbit.Application.Operations;
using Orbit.Infrastructure.Database;
using Orbit.Infrastructure.Identity;

namespace Orbit.Security;

/// <summary>注册控制台登录相关服务，提供登录和退出接口。</summary>
public static class AccountEndpoints
{
    private const string Scheme = CookieAuthenticationDefaults.AuthenticationScheme;

    /// <summary>按服务端集群划分票据用途，配置固定会话期限和每个来源地址的登录限流。</summary>
    public static void AddOrbitLogin(this IServiceCollection services, ServerOptions settings)
    {
        services.AddSingleton<IIdentityStore>(sp => new IdentityStore(settings.Database, settings.Server,
            sp.GetRequiredService<Orbit.Application.Clusters.IWriteConsensus>()));
        services.AddSingleton<IdentityService>();
        services.AddSingleton<RequestAuthenticator>();

        var keys = services.AddDataProtection().SetApplicationName("Orbit." + settings.Server.ClusterId);
        // 同集群节点需要相同的应用名、角色配置和密钥目录才能共用登录状态。
        if (settings.KeyDirectory is { } path)
            keys.PersistKeysToFileSystem(PrivateDirectory.Create(path));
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

    /// <summary>登录时保存用户名和版本，注销时清除当前浏览器中的票据。</summary>
    public static void MapAccounts(this RouteGroupBuilder api, Access access)
    {
        api.MapAccountManagement();
        api.MapPost("/session", async (HttpContext ctx, RequestAuthenticator auth, RuntimeMetrics metrics,
            ILogger<RequestAuthenticator> log) =>
        {
            if (!access.Enabled) throw new ApiError(ApiErrorCode.AuthenticationDisabled, "服务端已关闭认证，无须登录。");
            var login = await ctx.Request.Body<LoginRequest>();
            var identity = await auth.Token(login.Password ?? "", true, ctx.RequestAborted);
            if (identity is null || identity.Username != login.Username)
            {
                // 只记录来源。用户可能把密码误填到用户名中，用户名不能写入日志。
                metrics.Count("login_failures");
                log.LogWarning("登录失败，来源 {Address}", ctx.Connection.RemoteIpAddress);
                throw new ApiError(ApiErrorCode.InvalidCredentials, "用户名或密码不正确。");
            }
            var principal = new ClaimsPrincipal(new ClaimsIdentity([
                new Claim(ClaimTypes.Name, identity.Username),
                new Claim(RequestAuthenticator.VersionClaim, identity.Version)
            ], Scheme));
            await ctx.SignInAsync(Scheme, principal);
            return Results.Ok(new { identity.Username, identity.Permissions.Role });
        }).WithMetadata(new PublicOperation(), TrafficClass.Exempt).RequireRateLimiting("login");

        api.MapDelete("/session", async (HttpContext ctx) =>
        {
            await ctx.SignOutAsync(Scheme);
            return Results.NoContent();
        }).WithMetadata(new PublicOperation());
    }
}
