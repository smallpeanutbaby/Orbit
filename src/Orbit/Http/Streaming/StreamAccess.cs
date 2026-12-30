using Microsoft.AspNetCore.Authentication;
using Orbit.Domain.Identity;

namespace Orbit.Http.Streaming;

/// <summary>长连接不能永久沿用首次请求的身份快照。每帧发出前重新解析凭据并按目标核对授权。</summary>
internal static class StreamAccess
{
    internal static async Task<bool> Allowed(HttpRequest request, Func<Permissions, bool> check, CancellationToken ct)
    {
        var context = request.HttpContext;
        var services = context.RequestServices;
        if (!services.GetRequiredService<ServerOptions>().Access.Enabled) return true;
        var auth = services.GetRequiredService<RequestAuthenticator>();
        AuthenticatedAccount? current;
        if (request.Headers.TryGetValue("Authorization", out var header))
        {
            // 入口中间件已严格校验 Bearer 头。撤销、轮换和授权编辑都会反映在最新账号中。
            current = await auth.Token(header.ToString()[7..], false, ct);
        }
        else
        {
            var ticket = await context.AuthenticateAsync();
            if (ticket.Properties?.ExpiresUtc is not { } expiry || expiry <= DateTimeOffset.UtcNow) return false;
            current = await auth.Session(context);
        }
        return current is not null && current.Username == request.Scope().Actor && check(current.Permissions);
    }
}
