using System.Globalization;
using Orbit.Application.Configuration;

namespace Orbit.Http.Configuration;

/// <summary>元数据列表、正文导出和批量写入各自限定权限，批量导入沿用单条配置的格式及版本校验。</summary>
internal static class CatalogEndpoints
{
    internal static void MapCatalog(this RouteGroupBuilder configs)
    {
        configs.MapGet("/list", Search);
        configs.MapGet("/export", Export);
        configs.MapPost("/import", Import);
        configs.MapPost("/delete", Delete);
        configs.MapPut("/description", Describe);
        configs.MapPost("/clone", Clone);
        configs.MapGet("/quota", Quota).WithMetadata(new AdminOnly());
        configs.MapPut("/quota", SetQuota).WithMetadata(new AdminOnly());
    }

    private static ConfigFilter Filter(HttpRequest request, bool export)
    {
        var ns = ApiInput.Namespace(request.Field("namespaceId"));
        request.DemandNamespace(ns);
        var deleted = request.Field("deleted") switch
        {
            null or "false" => false,
            "true" when !export => true,
            _ => throw Fault.Invalid("deleted 仅可在列表中指定 true 或 false。")
        };
        var group = request.Field("group") is { } g ? ApiInput.Group(g) : null;
        var key = request.Field("key") is { } k ? ApiInput.Name(k, "key") : null;
        return new(ns, request.Permissions(), group, key, deleted, request.PageField("page", 1, 1_000_000),
            request.PageField("pageSize", export ? 100 : 50, 100), export ? null : Content(request, deleted));
    }

    // 查找内容保留首尾空格，例如用来区分缩进。只在一行之内匹配，结果才能指出行号。
    private static string? Content(HttpRequest request, bool deleted)
    {
        if (request.Field("content") is not { } text) return null;
        if (deleted) throw Fault.Invalid("已删除的配置没有正文，不能按 content 查找。");
        if (string.IsNullOrWhiteSpace(text) || text.Length > 200 || text.Any(c => char.IsControl(c) && c != '\t'))
            throw Fault.Invalid("content 长度应为 1 到 200，不能全是空白，也不能换行。");
        return text;
    }

    private static async Task<IResult> Search(HttpRequest request, ConfigurationCenter center, CancellationToken ct) =>
        Results.Ok(await center.Search(request.Scope(), Filter(request, export: false), ct));

    // 导出文件可直接导入空空间。默认只允许新建，覆盖已有键须由操作者显式指明目标版本。
    private static async Task<IResult> Export(HttpRequest request, ConfigurationCenter center, CancellationToken ct)
    {
        var filter = Filter(request, export: true);
        var page = await center.Export(request.Scope(), filter, ct);
        var headers = request.HttpContext.Response.Headers;
        headers["X-Orbit-Total"] = page.Total.ToString(CultureInfo.InvariantCulture);
        headers["X-Orbit-Page"] = filter.Page.ToString(CultureInfo.InvariantCulture);
        var items = page.Items.Select(row => new ExportItem(row.Group, row.Key, row.Format, row.Content,
            page.Descriptions.GetValueOrDefault(new(row.NamespaceId, row.Group, row.Key))));
        return Results.Ok(new { filter.NamespaceId, items });
    }

    private static async Task<IResult> Import(HttpRequest request, ConfigurationCenter center, CancellationToken ct)
    {
        var command = await request.Body<ImportRequest>();
        var ns = ApiInput.Namespace(command.NamespaceId);
        var items = command.Changes(ns);
        foreach (var item in items) request.Demand(item.Key, write: true);
        return Results.Ok(new { imported = await center.Import(request.Scope(), ns, items, ct) });
    }

    private static async Task<IResult> Delete(HttpRequest request, ConfigurationCenter center, CancellationToken ct)
    {
        var command = await request.Body<DeleteRequest>();
        var ns = ApiInput.Namespace(command.NamespaceId);
        var items = command.Changes(ns);
        foreach (var item in items) request.Demand(item.Key, write: true);
        return Results.Ok(new { deleted = await center.Delete(request.Scope(), ns, items, ct) });
    }

    private static async Task<IResult> Describe(HttpRequest request, ConfigurationCenter center, CancellationToken ct)
    {
        var command = await request.Body<DescriptionRequest>();
        var key = command.Identity();
        request.Demand(key, write: true);
        var description = await center.Describe(request.Scope(), key,
            command.Description ?? throw Fault.Invalid("缺少 description。清除说明时请传空字符串。"), ct);
        return Results.Ok(new { key.NamespaceId, key.Group, key = key.Name, description });
    }

    private static async Task<IResult> Clone(HttpRequest request, ConfigManagement service, CancellationToken ct)
    {
        var body = await request.Body<CloneRequest>();
        var source = new ConfigAddress(body.Key, body.NamespaceId, body.Group).Identity();
        var target = new ConfigAddress(body.TargetKey ?? source.Name,
            ApiInput.Name(body.TargetNamespaceId, "targetNamespaceId"), body.TargetGroup ?? source.Group).Identity();
        request.Demand(source);
        request.Demand(target, write: true);
        return Results.Ok(await service.Clone(request.Scope(), source, body.SourceRevision, target, body.ExpectedRevision, ct));
    }

    private static async Task<IResult> Quota(HttpRequest request, ConfigManagement service, CancellationToken ct) =>
        Results.Ok(await service.Quota(request.Scope(), ApiInput.Namespace(request.Field("namespaceId")), ct));

    private static async Task<IResult> SetQuota(HttpRequest request, ConfigManagement service, CancellationToken ct)
    {
        var body = await request.Body<QuotaRequest>();
        if (body.MaxKeys is null || body.MaxBytes is null) throw Fault.Invalid("必须同时指定 maxKeys 和 maxBytes。");
        return Results.Ok(await service.SetQuota(request.Scope(), ApiInput.Namespace(body.NamespaceId),
            body.MaxKeys.Value, body.MaxBytes.Value, ct));
    }
}
