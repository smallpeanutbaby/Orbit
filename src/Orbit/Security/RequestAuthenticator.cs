using System.Text;
using Orbit.Application.Identity;

namespace Orbit.Security;

/// <summary>集中验证部署令牌与动态账号。浏览器会话和带认证头的请求共用同一入口集群。</summary>
internal sealed class RequestAuthenticator(ServerOptions options, IdentityService identities)
{
    /// <summary>票据中用于核对令牌轮换及授权变更的版本声明。</summary>
    internal const string VersionClaim = "orbit:version";

    /// <summary>个人账号和固定角色可登录控制台。服务账号只能通过显式令牌调用。</summary>
    internal async Task<AuthenticatedAccount?> Token(string token, bool browser, CancellationToken ct, bool duringOutage = false)
    {
        if (token.Length is < 24 or > 512) return null;
        if (options.Access.Resolve(token) is { } role) return options.Access.BuiltIn(role);
        return AuthenticatedAccount.From(await identities.Authenticate(options.Server.ClusterId, token, browser, ct, duringOutage));
    }

    /// <summary>
    /// 核对 Authorization 头。应用用 Basic 提交账号和密码，两者须属于同一账号。Bearer 只提交密码，用于脚本和已有的客户端。
    /// </summary>
    internal async Task<AuthenticatedAccount?> Header(string header, CancellationToken ct, bool duringOutage = false)
    {
        if (header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return await Token(header[7..], false, ct, duringOutage);
        if (!header.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase) || Decode(header[6..]) is not var (username, password))
            return null;
        var identity = await Token(password, false, ct, duringOutage);
        return identity?.Username == username ? identity : null;
    }

    // 账号名不含冒号，首个冒号之后都是密码。
    private static (string Username, string Password)? Decode(string encoded)
    {
        var bytes = new byte[768];
        if (!Convert.TryFromBase64String(encoded, bytes, out var length)) return null;
        var text = Encoding.UTF8.GetString(bytes, 0, length);
        var colon = text.IndexOf(':');
        return colon > 0 ? (text[..colon], text[(colon + 1)..]) : null;
    }

    /// <summary>固定角色由部署配置定义，核对时不访问数据库。</summary>
    internal static bool IsBuiltIn(string username) => username is "admin" or "writer" or "reader";

    /// <summary>每次请求重新核对版本，数据库读取失败时不沿用历史授权。</summary>
    internal async Task<AuthenticatedAccount?> Session(HttpContext ctx)
    {
        if (ctx.User.Identity?.Name is not { } username || ctx.User.FindFirst(VersionClaim)?.Value is not { } version)
            return null;
        if (IsBuiltIn(username))
        {
            var identity = options.Access.BuiltIn(username);
            return identity?.Version == version ? identity : null;
        }
        return AuthenticatedAccount.From(await identities.Resume(options.Server.ClusterId, username, version, ctx.RequestAborted));
    }
}
