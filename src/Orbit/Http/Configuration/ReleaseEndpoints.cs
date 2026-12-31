using Orbit.Application.Configuration;
using Orbit.Domain.Configuration;

namespace Orbit.Http.Configuration;

/// <summary>发布申请按空间和编号定位。审核与放量需要管理员，提交或撤销需要目标键写权限。</summary>
internal static class ReleaseEndpoints
{
    internal static void MapReleases(this RouteGroupBuilder configs)
    {
        var releases = configs.MapGroup("/releases");
        releases.MapPost("", Submit);
        releases.MapGet("", List);
        releases.MapGet("/{id:long}", Get);
        foreach (var action in new[] { "approve", "reject", "promote", "cancel" })
        {
            var route = releases.MapPost("/{id:long}/" + action,
                (long id, HttpRequest request, ReleaseService service, CancellationToken ct) =>
                    Decide(id, action, request, service, ct));
            if (action != "cancel") route.WithMetadata(new AdminOnly());
        }
    }

    private static string Namespace(HttpRequest request)
    {
        var ns = ApiInput.Namespace(request.Field("namespaceId"));
        request.DemandNamespace(ns);
        return ns;
    }

    private static async Task<IResult> List(HttpRequest request, ReleaseService service, CancellationToken ct)
    {
        var raw = request.Field("before");
        long? before = raw is null ? null : long.TryParse(raw, out var value) && value > 0
            ? value : throw Fault.Invalid("before 须为正整数。");
        var items = await service.List(request.Scope(), Namespace(request), before, request.Permissions(), ct);
        return Results.Ok(new { items });
    }

    private static async Task<IResult> Get(long id, HttpRequest request, ReleaseService service, CancellationToken ct)
    {
        var release = await service.Get(request.Scope(), Namespace(request), id, ct);
        request.Demand(release.Change.Key);
        return Detail(release);
    }

    private static async Task<IResult> Submit(HttpRequest request, ReleaseService service, CancellationToken ct)
    {
        var command = await request.Body<ReleaseRequest>();
        var change = command.ToChange();
        request.Demand(change.Key, write: true);
        return Detail(await service.Submit(request.Scope(), change, command.Percentage, command.Targets?.ToTargets(), ct));
    }

    private static async Task<IResult> Decide(long id, string action, HttpRequest request, ReleaseService service,
        CancellationToken ct)
    {
        var ns = Namespace(request);
        // 申请的配置键不可编辑。权限检查后仍由写事务核对最新状态，避免重复审批。
        var current = await service.Get(request.Scope(), ns, id, ct);
        request.Demand(current.Change.Key, write: true);
        return Detail(await service.Decide(request.Scope(), ns, id, action, ct));
    }

    private static IResult Detail(ConfigRelease release)
    {
        var row = ReleaseSummary.Of(release);
        return Results.Ok(new
        {
            row.Id, row.NamespaceId, row.Group, row.Key, row.Format, row.Delete, release.Change.Content,
            row.ExpectedRevision, row.Percentage, row.Status, row.Author, row.Reviewer, row.CreatedAt, row.UpdatedAt,
            row.Targets
        });
    }
}
