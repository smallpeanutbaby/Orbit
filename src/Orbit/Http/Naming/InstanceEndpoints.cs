using Orbit.Application.Naming;

namespace Orbit.Http.Naming;

/// <summary>管理实例注册、局部变更、注销及续约。创建操作不会覆盖已有实例。</summary>
internal static class InstanceEndpoints
{
    internal static void MapInstances(this RouteGroupBuilder api)
    {
        var instances = api.MapGroup("/instances");
        instances.MapGet("", Get);
        instances.MapPost("", Save);
        instances.MapPatch("", Save);
        instances.MapDelete("", Delete);
        instances.MapPost("/heartbeat", Heartbeat);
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
