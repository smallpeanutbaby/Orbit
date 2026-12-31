using Ocelot.DependencyInjection;
using Ocelot.Middleware;
using Orbit.Client;
using Orbit.Client.Services;
using Orbit.Ocelot;

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddJsonFile("ocelot.json", optional: false, reloadOnChange: false);

// 网关显式选定服务范围。业务实例只能改变地址，无法发布新路由或改变下游路径。
var target = new OrbitServiceTarget("orders",
    builder.Configuration["ORBIT_NAMESPACE"] ?? "public",
    builder.Configuration["ORBIT_GROUP"] ?? "DEFAULT_GROUP",
    builder.Configuration["ORBIT_ZONES"]?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));

// 连接池和 SDK 与宿主同寿命，关闭自动重定向，避免将发现请求转到其他入口。
builder.Services.AddSingleton(_ => new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
{
    Timeout = TimeSpan.FromSeconds(5)
});
builder.Services.AddSingleton(services => new OrbitClient(services.GetRequiredService<HttpClient>(),
    [new Uri(builder.Configuration["ORBIT_URL"] ?? "http://127.0.0.1:8848")],
    builder.Configuration["ORBIT_USERNAME"], builder.Configuration["ORBIT_PASSWORD"],
    expectedClusterId: builder.Configuration["ORBIT_CLUSTER_ID"] ?? "default",
    appId: "ocelot-gateway"));
builder.Services.AddOcelot(builder.Configuration).AddOrbitDiscovery(target);

var app = builder.Build();
await app.UseOcelot();
await app.RunAsync();
