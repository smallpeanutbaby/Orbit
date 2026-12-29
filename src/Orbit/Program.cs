using System.Text.Json.Serialization;
using Orbit.Http.Configuration;
using Orbit.Http.Management;
using Orbit.Http.Naming;
using Orbit.Infrastructure.Database;

var builder = WebApplication.CreateBuilder(args);
var settings = ServerOptions.Read(builder);
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
builder.WebHost.UseUrls(settings.Urls).ConfigureKestrel(server =>
{
    server.AddServerHeader = false;
    server.Limits.MaxRequestBodySize = 1024 * 1024;
});
// 由宿主持有文件锁的生命周期，确保最后一个业务请求结束后再释放。
using var store = new OrbitStore(settings.Database, settings.Server);
builder.Services.AddOrbit(settings, store);
// 拒绝未知字段和以字符串传入的数字。避免拼错配置键时仍按缺省值写入。
builder.Services.ConfigureHttpJsonOptions(json =>
{
    json.SerializerOptions.NumberHandling = JsonNumberHandling.Strict;
    json.SerializerOptions.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow;
});

var app = builder.Build();
// 先完成建表和升级，后台节点加入集群后才开始接受请求。
await store.Initialize(app.Lifetime.ApplicationStopping);

// 来源校验覆盖静态资源，登录与业务角色判断需要先由路由提供端点元数据。
app.UseMiddleware<RequestBoundary>();
app.UseStatusCodePages(async page =>
{
    var status = page.HttpContext.Response.StatusCode;
    var detail = status switch
    {
        404 => "请求的资源不存在。",
        405 => "该资源不支持此请求方法。",
        429 => "登录请求过于频繁，请稍后重试。",
        503 => "节点尚未就绪。",
        _ => "请求未完成。"
    };
    await Results.Problem(detail: detail, statusCode: status).ExecuteAsync(page.HttpContext);
});
app.UseDefaultFiles();
app.UseStaticFiles();
app.UseRouting();
app.UseRateLimiter();
app.UseAuthentication();
app.UseMiddleware<ScopeMiddleware>();

// 负载均衡器可以在不持有角色令牌的情况下检查本节点的续约状态。
app.MapGet("/health", (NodeWorker worker) => worker.Ready
    ? Results.Json(new { status = "UP", application = "Orbit" })
    : Results.StatusCode(503)).WithMetadata(new PublicOperation());
// 所有业务路由在一个版本前缀下注册，健康检查保持独立。
var api = app.MapGroup("/api/v1");
api.MapAccounts(settings.Access);
api.MapInstances();
api.MapServices();
api.MapConfigs();
api.MapManagement();
app.Lifetime.ApplicationStarted.Register(() =>
    app.Logger.LogInformation("Orbit {Version} {Cluster}/{Node} · {Provider} · {Urls}",
        settings.Server.Version, settings.Server.ClusterId, settings.Server.NodeId,
        settings.Server.Provider, string.Join(", ", app.Urls)));
await app.RunAsync();
