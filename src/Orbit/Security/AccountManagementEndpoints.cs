using Orbit.Application.Identity;

namespace Orbit.Security;

/// <summary>管理员按目标集群管理动态账号。只有创建和更换密码会返回新密码。</summary>
internal static class AccountManagementEndpoints
{
    internal static void MapAccountManagement(this RouteGroupBuilder api)
    {
        var managed = api.MapGroup("").WithMetadata(new AdminOnly());
        // 关闭认证时没有管理员登录过程，禁止在此模式下修改后续启用认证时生效的共享账号。
        managed.AddEndpointFilter(async (context, next) =>
        {
            if (!context.HttpContext.RequestServices.GetRequiredService<ServerOptions>().Access.Enabled)
                throw new ApiError(ApiErrorCode.AdminRequired, "服务端已关闭认证，启用后才能管理账号。");
            return await next(context);
        });
        managed.MapRoles();
        var accounts = managed.MapGroup("/accounts");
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
        var issued = await identities.Create(request.Scope(), body.Username, body.Kind, body.Grants, body.Roles, ct);
        return Results.Json(issued, statusCode: StatusCodes.Status201Created);
    }

    private static async Task<IResult> Edit(string username, HttpRequest request, IdentityService identities, CancellationToken ct)
    {
        var body = await request.Body<EditAccount>();
        return Results.Ok(await identities.Edit(request.Scope(), username, body.Version,
            body.Enabled ?? throw Fault.Invalid("须明确指定 enabled。"), body.Grants, body.Roles, ct));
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
