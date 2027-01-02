using Orbit.Application.Naming;
using Orbit.Domain.Naming;
using Orbit.Http.Streaming;

namespace Orbit.Http.Naming;

/// <summary>管理实例注册、局部变更、注销及续约。创建操作不会覆盖已有实例。</summary>
internal static class InstanceEndpoints
{
    internal static void MapInstances(this RouteGroupBuilder api)
    {
        var instances = api.MapGroup("/instances");
        instances.MapGet("", Get).WithMetadata(new OutageOperation(), TrafficClass.Reads);
        instances.MapPost("", Save).WithMetadata(new OutageOperation(), TrafficClass.Registrations);
        instances.MapPatch("", Save).WithMetadata(new OutageOperation(), TrafficClass.Registrations);
        instances.MapDelete("", Delete).WithMetadata(new OutageOperation(), TrafficClass.Exempt);
        instances.MapPost("/heartbeat", Heartbeat).WithMetadata(new OutageOperation(), TrafficClass.Exempt);
        instances.MapGet("/connection", Connect).WithMetadata(TrafficClass.Connections);
        instances.MapPost("/batch", Batch).WithMetadata(new OutageOperation());
        instances.MapGet("/overrides", Overrides);
    }

    private static async Task<IResult> Get(HttpRequest request, Registry registry, CancellationToken ct)
    {
        var key = InstanceAddress.FromQuery(request);
        request.Demand(key.Service);
        var host = await registry.Get(request.Scope(), key, ct);
        return Results.Ok(InstanceView.From(host));
    }

    private static async Task<IResult> Save(HttpRequest request, Registry registry, CancellationToken ct)
    {
        var body = await request.Body<InstanceCommand>();
        var update = HttpMethods.IsPatch(request.Method);
        var key = body.Identity();
        request.Demand(key.Service, true);
        var host = await registry.Register(request.Scope(), key, body.Patch(), update, ct, body.ExpectedState);
        return Results.Json(InstanceView.From(host), statusCode: update ? 200 : 201);
    }

    private static async Task<IResult> Delete(HttpRequest request, Registry registry, CancellationToken ct)
    {
        var key = InstanceAddress.FromQuery(request);
        request.Demand(key.Service, true);
        await registry.Remove(request.Scope(), key, ct, request.Field("expectedState"));
        return Results.NoContent();
    }

    // 保持连接等同于续约，需要写权限。代次由服务端在注册时分配，其他进程无法得知。
    private static Task Connect(HttpRequest request)
    {
        var key = InstanceAddress.FromQuery(request);
        request.Demand(key.Service, true);
        return InstanceStream.Run(request, key, ApiInput.Name(request.Field("registration"), "registration"));
    }

    // 先核对全部实例的权限，再开始写入，避免部分授权的请求泄露其他服务的状态。
    private static async Task<IResult> Batch(HttpRequest request, Registry registry, CancellationToken ct)
    {
        var body = await request.Body<InstanceBatch>();
        var changes = body.Changes();
        foreach (var service in changes.Select(change => change.Key.Service).Distinct()) request.Demand(service, true);
        if (body.Action == "remove")
            return Results.Ok(new { count = await registry.RemoveAll(request.Scope(), changes, ct), items = Array.Empty<InstanceView>() });
        var hosts = body.Action switch
        {
            "register" or "update" => await registry.RegisterAll(request.Scope(), changes, body.Action == "update", ct),
            "override" => (IEnumerable<Instance?>)await registry.Override(request.Scope(), changes, ct),
            "restore" => await registry.Restore(request.Scope(), changes, ct),
            _ => throw Fault.Invalid("action 须为 register、update、remove、override 或 restore。")
        };
        // 运维设置可以在实例注册之前保存，返回的列表只包含目前存在的实例。
        return Results.Ok(new { count = changes.Length, items = hosts.OfType<Instance>().Select(InstanceView.From) });
    }

    // 省略服务名时列出整个命名空间，只返回账号有权读取的服务。
    private static async Task<IResult> Overrides(HttpRequest request, Registry registry, CancellationToken ct)
    {
        var permissions = request.Permissions();
        ServiceKey? service = request.Field("service") is null ? null
            : InstanceAddress.ForService(request.Field("namespaceId"), request.Field("group"), request.Field("service"));
        var ns = service?.NamespaceId ?? ApiInput.Namespace(request.Field("namespaceId"));
        if (service is { } target) request.Demand(target);
        else request.DemandNamespace(ns);
        var items = await registry.Overrides(request.Scope(), ns, service, ct);
        return Results.Ok(new { items = items.Where(item => permissions.Allows(item.Key.Service)).Select(OverrideView.From) });
    }

    // 续约与间隔都取自同一事务的租约策略，失效实例必须重新注册。
    private static async Task<IResult> Heartbeat(HttpRequest request, Registry registry, CancellationToken ct)
    {
        var body = await request.Body<HeartbeatRequest>();
        var key = body.Identity();
        request.Demand(key.Service, true);
        var interval = await registry.Renew(request.Scope(), key, ct, body.ExpectedState)
            ?? throw new Fault(ErrorCode.InstanceNotFound, "实例已过期或不存在，请重新注册。");
        return Results.Ok(new { intervalMs = interval });
    }
}
