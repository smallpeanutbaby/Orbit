namespace Orbit.Security;

public static class RequestScope
{
    public static UserScope Scope(this HttpRequest request) =>
        (UserScope)request.HttpContext.Items[typeof(UserScope)]!;
}

internal sealed class ScopeMiddleware(RequestDelegate next, ServerOptions options)
{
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
        var role = "admin";
        if (access.Enabled)
        {
            var header = request.Headers.Authorization.ToString();
            if (header.Length != 0)
                role = header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                    ? access.Resolve(header[7..]) : null;
            else
            {
                role = ctx.User.Identity?.Name;
                if (role is not null && !HttpMethods.IsGet(request.Method) && request.Headers["X-Orbit"] != "console")
                    throw new ApiError(403, "控制台请求缺少必要的标识。");
            }
            if (!access.Active(role)) throw new ApiError(401, "请先登录。");
            if (role != "admin" && endpoint.Metadata.GetMetadata<AdminOnly>() is not null)
                throw new ApiError(403, "当前操作需要管理员角色。");
            if (role == "reader" && !HttpMethods.IsGet(request.Method) &&
                endpoint.Metadata.GetMetadata<ReadOperation>() is null)
                throw new ApiError(403, "只读用户不能执行此操作。");
        }
        var cluster = options.Server.ClusterId;
        if (request.Headers.TryGetValue("X-Orbit-Cluster", out var selected) && selected.ToString() != cluster)
        {
            if (role != "admin" || !access.Enabled) throw new ApiError(403, "跨集群管理需要管理员登录。");
            cluster = ServerOptions.CheckId(selected.ToString());
        }
        ctx.Items[typeof(UserScope)] = new UserScope(cluster, role!);
        await next(ctx);
    }
}
