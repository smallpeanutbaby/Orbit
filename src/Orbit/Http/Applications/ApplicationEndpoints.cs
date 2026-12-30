using Orbit.Application.Applications;
using Orbit.Http.Naming;

namespace Orbit.Http.Applications;

/// <summary>应用目录按可见的资源裁剪。维护归属和依赖属于管理操作，不能由已有服务写权限推断。</summary>
internal static class ApplicationEndpoints
{
    internal static void MapApplications(this RouteGroupBuilder api)
    {
        api.MapGet("/applications", List);
        api.MapGet("/applications/{code}", Detail);
        api.MapPut("/applications", Save).WithMetadata(new AdminOnly());
        api.MapDelete("/applications/{code}", Delete).WithMetadata(new AdminOnly());
    }

    private static string Namespace(HttpRequest request)
    {
        var ns = ApiInput.Namespace(request.Field("namespaceId"));
        request.DemandNamespace(ns);
        return ns;
    }

    private static async Task<IResult> List(HttpRequest request, ApplicationCatalog catalog, CancellationToken ct) =>
        Results.Ok(await catalog.List(request.Scope(), Namespace(request), request.Permissions(), ct));

    private static async Task<IResult> Detail(string code, HttpRequest request, ApplicationCatalog catalog,
        CancellationToken ct)
    {
        var view = await catalog.Detail(request.Scope(), Namespace(request), code, request.Permissions(), ct);
        return Results.Ok(new
        {
            view.Application, instances = view.Instances.Select(InstanceView.From),
            view.Configs, view.Releases, view.Dependents, view.Accounts
        });
    }

    private static async Task<IResult> Save(HttpRequest request, ApplicationCatalog catalog, CancellationToken ct)
    {
        var command = await request.Body<ApplicationRequest>();
        return Results.Ok(await catalog.Save(request.Scope(), command.Draft(), command.ExpectedState, ct));
    }

    private static async Task<IResult> Delete(string code, HttpRequest request, ApplicationCatalog catalog,
        CancellationToken ct)
    {
        var state = ApiInput.Name(request.Field("expectedState"), "expectedState");
        await catalog.Delete(request.Scope(), Namespace(request), code, state, ct);
        return Results.NoContent();
    }
}
