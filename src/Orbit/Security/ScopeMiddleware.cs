using Orbit.Domain.Identity;

namespace Orbit.Security;

/// <summary>先验证入口集群内的身份，再处理角色限制与管理员跨集群选择。</summary>
internal sealed class ScopeMiddleware(RequestDelegate next, ServerOptions options, RequestAuthenticator auth)
{
    /// <summary>公共路由跳过认证，其他路由都获得实际用户名和独立的权限快照。</summary>
    public async Task InvokeAsync(HttpContext ctx)
    {
        var endpoint = ctx.GetEndpoint();
        if (endpoint is null || endpoint.Metadata.GetMetadata<PublicOperation>() is not null)
        {
            await next(ctx);
            return;
        }

        var request = ctx.Request;
        var access = options.Access;
        var identity = access.Enabled
            ? await Authenticate(ctx) ?? throw new ApiError(ApiErrorCode.AuthenticationRequired, "请先登录。")
            : new AuthenticatedAccount("admin", Permissions.BuiltIn("admin"), "");
        var role = identity.Permissions.Role;
        if (role != "admin" && endpoint.Metadata.GetMetadata<AdminOnly>() is not null)
            throw new ApiError(ApiErrorCode.AdminRequired, "当前操作需要管理员角色。");
        if (role == "reader" && !HttpMethods.IsGet(request.Method) &&
            endpoint.Metadata.GetMetadata<ReadOperation>() is null)
            throw new ApiError(ApiErrorCode.PermissionDenied, "只读用户不能执行此操作。");

        var cluster = options.Server.ClusterId;
        if (request.Headers.TryGetValue("X-Orbit-Cluster", out var selected) && selected.ToString() != cluster)
        {
            if (role != "admin" || !access.Enabled) throw new ApiError(ApiErrorCode.AdminRequired, "跨集群管理需要管理员登录。");
            cluster = ServerOptions.CheckId(selected.ToString());
        }
        ctx.Items[typeof(UserScope)] = new UserScope(cluster, identity.Username);
        ctx.Items[typeof(Permissions)] = identity.Permissions;
        await next(ctx);
    }

    // 请求显式提供认证头时，即使头为空也不回退到浏览器会话。
    private async Task<AuthenticatedAccount?> Authenticate(HttpContext ctx)
    {
        var request = ctx.Request;
        if (request.Headers.TryGetValue("Authorization", out var values))
        {
            var header = values.ToString();
            return header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                ? await auth.Token(header[7..], false, ctx.RequestAborted,
                    ctx.GetEndpoint()?.Metadata.GetMetadata<OutageOperation>() is not null) : null;
        }
        var identity = await auth.Session(ctx);
        if (identity is not null && !HttpMethods.IsGet(request.Method) && request.Headers["X-Orbit"] != "console")
            throw new ApiError(ApiErrorCode.CrossSiteRequest, "控制台请求缺少必要的标识。");
        return identity;
    }
}
