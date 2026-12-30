using Orbit.Application.Identity;

namespace Orbit.Security;

/// <summary>管理员按目标集群管理动态账号。只有创建和轮换会返回新令牌。</summary>
internal static class AccountManagementEndpoints
{
    internal static void MapAccountManagement(this RouteGroupBuilder api)
    {
        var accounts = api.MapGroup("/accounts").WithMetadata(new AdminOnly());
        // 本机模式没有管理员登录过程，禁止在此模式下修改后续启用认证时生效的共享账号。
        accounts.AddEndpointFilter(async (context, next) =>
        {
            if (!context.HttpContext.RequestServices.GetRequiredService<ServerOptions>().Access.Enabled)
                throw new ApiError(ApiErrorCode.AdminRequired, "账号管理需要启用管理员认证。");
            return await next(context);
        });
        accounts.MapGet("", List);
        accounts.MapPost("", Create);
        accounts.MapPut("/{username}", Edit);
        accounts.MapPost("/{username}/rotate", Rotate);
        accounts.MapPost("/{username}/revoke", Revoke);
    }

    private static async Task<IResult> List(HttpRequest request, IdentityService identities, CancellationToken ct) =>
        Results.Ok(new { items = await identities.List(request.Scope(), ct) });

    private static async Task<IResult> Create(HttpRequest request, IdentityService identities, CancellationToken ct)
    {
        var body = await request.Body<CreateAccount>();
        var issued = await identities.Create(request.Scope(), body.Username, body.Kind, body.Grants, ct);
        return Results.Json(issued, statusCode: StatusCodes.Status201Created);
    }

    private static async Task<IResult> Edit(string username, HttpRequest request, IdentityService identities, CancellationToken ct)
    {
        var body = await request.Body<EditAccount>();
        return Results.Ok(await identities.Edit(request.Scope(), username, body.Version,
            body.Enabled ?? throw Fault.Invalid("须明确指定 enabled。"), body.Grants, ct));
    }

    private static async Task<IResult> Rotate(string username, HttpRequest request, IdentityService identities, CancellationToken ct)
    {
        var body = await request.Body<AccountVersion>();
        return Results.Ok(await identities.Rotate(request.Scope(), username, body.Version, ct));
    }

    private static async Task<IResult> Revoke(string username, HttpRequest request, IdentityService identities, CancellationToken ct)
    {
        var body = await request.Body<AccountVersion>();
        return Results.Ok(await identities.Revoke(request.Scope(), username, body.Version, ct));
    }
}
