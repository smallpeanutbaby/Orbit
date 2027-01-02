using System.Text.Json.Serialization;
using Orbit.Http;
using Orbit.Http.Configuration;
using Orbit.Http.Applications;
using Orbit.Http.Streaming;
using Orbit.Http.Management;
using Orbit.Http.Naming;
using Orbit.Infrastructure.Database;
using Orbit.Infrastructure.Persistence;
using Orbit.Application.Operations;

var builder = WebApplication.CreateBuilder(args);
// 框架的日志默认只输出警告。作为最先的来源，环境变量、设置文件和运行中的修改都可以覆盖。
builder.Configuration.Sources.Insert(0, new Microsoft.Extensions.Configuration.Memory.MemoryConfigurationSource
{
    InitialData = [new("Logging:LogLevel:Microsoft.AspNetCore", "Warning")]
});
var logLevels = new RuntimeLogLevels();
builder.Configuration.Sources.Add(logLevels);
builder.Services.AddSingleton(logLevels);
var settings = ServerOptions.Read(builder);
builder.WebHost.UseUrls(settings.Urls).ConfigureKestrel(server =>
{
    server.AddServerHeader = false;
    server.Limits.MaxRequestBodySize = 1024 * 1024;
});
// 由宿主持有文件锁的生命周期，确保最后一个业务请求结束后再释放。
var section = builder.Configuration.GetSection("Orbit");
var protection = new ConfigProtection(section["ConfigKeys"]);
var plan = RecoveryOptions.Read(section.GetSection("Recovery"), builder.Environment);
using var consensus = new Orbit.Infrastructure.Consensus.EtcdConsensus(
    section["Consensus:Endpoints"], section["Consensus:Token"]);
if (plan.Action is "serve" or "promote" or "lease")
    await consensus.Initialize(CancellationToken.None);
if (plan.Action != "serve")
{
    await RecoveryCommands.Run(plan, settings, protection, consensus);
    return;
}
// 锁定密码之后才能注册登录服务。恢复命令不接受请求，不需要密码。
var password = AdminPassword.Prepare(settings);
var metrics = new RuntimeMetrics();
builder.Services.AddSingleton<Orbit.Application.Clusters.IWriteConsensus>(consensus);
builder.Services.AddSingleton(metrics);
using var store = new OrbitStore(settings.Database, settings.Server, protection, metrics, consensus);
builder.Services.AddOrbit(settings, store, section);
if (plan.Interval > 0)
{
    builder.Services.AddSingleton(plan);
    builder.Services.AddHostedService<BackupWorker>();
}
// 拒绝未知字段、重复字段和以字符串传入的数字。避免拼错配置键时仍按缺省值写入，或让请求含义取决于字段顺序。
builder.Services.ConfigureHttpJsonOptions(json =>
{
    json.SerializerOptions.NumberHandling = JsonNumberHandling.Strict;
    json.SerializerOptions.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow;
    json.SerializerOptions.AllowDuplicateProperties = false;
});

var app = builder.Build();
// 先完成建表和升级，后台节点加入集群后才开始接受请求。
await store.Initialize((error, delay) => app.Logger.LogWarning(
    "暂时无法连接数据库，{Seconds} 秒后重试。{Reason}", delay.TotalSeconds, error.Message), app.Lifetime.ApplicationStopping);
if (settings.Database.ReadsBlockWrites)
    app.Logger.LogWarning("数据库没有开启快照隔离，读取和写入会互相等待。建议由管理员执行 {Statement}，再重启节点。",
        "ALTER DATABASE CURRENT SET ALLOW_SNAPSHOT_ISOLATION ON");
// 没有启用认证时本机进程本来就有管理权限，不需要提示。
if (settings.Access.Enabled && settings.Database.Engine == Engine.SQLite && PrivateDirectory.IsExposed(settings.Database.DirectoryPath))
    app.Logger.LogWarning("本机其他用户可以直接读取数据库文件，不需要令牌。建议执行 chmod 700 {Directory}", settings.Database.DirectoryPath);

// 先还原代理之前的来源，后续校验、限流和 Cookie 才能使用浏览器实际访问的地址。
app.UseTrustedProxies(settings.TrustedProxies);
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
    await ApiProblem.Write(page.HttpContext, status, ApiErrorCode.ForStatus(status), detail);
});
app.UseDefaultFiles();
app.UseStaticFiles();
app.UseRouting();
app.UseRateLimiter();
app.UseMiddleware<TrafficMiddleware>();
app.UseAuthentication();
app.UseMiddleware<ScopeMiddleware>();

app.MapGet("/health", Readiness.Check).WithMetadata(new PublicOperation());
app.MapGet("/health/live", Readiness.Live).WithMetadata(new PublicOperation());
app.MapGet("/health/read", Readiness.CheckReads).WithMetadata(new PublicOperation());
// 所有业务路由在一个版本前缀下注册，健康检查保持独立。
// 没有单独标记的接口都计入管理类流量。
var api = app.MapGroup("/api/v1").WithMetadata(TrafficClass.Management);
api.MapAccounts(settings.Access);
api.MapInstances();
api.MapApplications();
api.MapStreams();
api.MapServices();
api.MapConfigs();
api.MapManagement();
api.MapOperations();
api.MapRuntime();
app.MapPeers();
app.MapGet("/metrics", Prometheus.Render).WithMetadata(new AdminOnly());
app.Lifetime.ApplicationStarted.Register(() =>
{
    app.Logger.LogInformation("Orbit {Version} {Cluster}/{Node} · {Provider} · {Urls}",
        settings.Server.Version, settings.Server.ClusterId, settings.Server.NodeId,
        settings.Server.Provider, string.Join(", ", app.Urls));
    // 密码只在生成时输出一次，之后的日志只提示保存位置。
    if (password is { Created: true })
        app.Logger.LogWarning("已生成管理员密码。用户名 admin，密码 {Password}，保存在 {Path}。", password.Value, password.Path);
    else if (password is not null)
        app.Logger.LogInformation("管理员用户名为 admin，密码保存在 {Path}。", password.Path);
    else if (!settings.Access.Enabled)
        app.Logger.LogWarning("已通过 Orbit__AllowAnonymous 关闭认证，本机的所有请求都有管理权限。");
});
// 宿主结束后不能再读取 Lifetime，需要提前保存。
var stopping = app.Lifetime.ApplicationStopping;
try { await app.RunAsync(); }
// 等待接管旧节点记录时收到停止信号，属于正常退出。
catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
