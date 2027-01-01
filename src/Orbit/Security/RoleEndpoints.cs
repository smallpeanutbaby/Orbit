using Orbit.Application.Identity;

namespace Orbit.Security;

/// <summary>管理员按目标集群管理自定义角色。角色不能授予管理员权限。</summary>
internal static class RoleEndpoints
{
    internal static void MapRoles(this RouteGroupBuilder api)
    {
        api.MapGet("/roles", List);
        api.MapPost("/roles", Create);
        api.MapPut("/roles/{name}", Edit);
        api.MapDelete("/roles/{name}", Drop);
    }

    private static async Task<IResult> List(HttpRequest request, IdentityService identities, CancellationToken ct) =>
        Results.Ok(new
        {
            items = (await identities.Roles(request.Scope(), ct)).Select(item => new
            {
                item.Role.Name, item.Role.Description, item.Role.Grants, item.Role.Version, item.Accounts
            })
        });

    private static async Task<IResult> Create(HttpRequest request, IdentityService identities, CancellationToken ct)
    {
        var body = await request.Body<CreateRole>();
        return Results.Json(await identities.CreateRole(request.Scope(), body.Name, body.Description, body.Grants, ct),
            statusCode: StatusCodes.Status201Created);
    }

    private static async Task<IResult> Edit(string name, HttpRequest request, IdentityService identities, CancellationToken ct)
    {
        var body = await request.Body<EditRole>();
        return Results.Ok(await identities.EditRole(request.Scope(), name, body.Version, body.Description, body.Grants, ct));
    }

    private static async Task<IResult> Drop(string name, HttpRequest request, IdentityService identities, CancellationToken ct)
    {
        await identities.DropRole(request.Scope(), name, request.Field("version") ?? "", ct);
        return Results.NoContent();
    }
}
