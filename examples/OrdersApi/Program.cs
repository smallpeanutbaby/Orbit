using Microsoft.Extensions.Options;
using Orbit.Extensions;
using OrdersApi;

// dotnet run --project examples/OrdersApi，账号和密码通过环境变量 OrbitClient__Username 和 OrbitClient__Password 注入。
var builder = WebApplication.CreateBuilder(args);
var port = builder.Configuration.GetValue("Port", 18080);
builder.WebHost.UseUrls($"http://127.0.0.1:{port}");

// 示例允许配置暂不存在，先用本地默认值启动。生产环境缺少配置就不能运行时，去掉 optional。
builder.AddOrbit()
    .AddConfig("orders.json", optional: true, section: "Orders")
    // RemoveOnDisconnect 为真时，进程崩溃后注册中心在几秒内移除实例，不必等到租约过期。
    .AddRegistration("orders", port, ip: "127.0.0.1",
        settings: new() { RemoveOnDisconnect = builder.Configuration.GetValue("RemoveOnDisconnect", false) });
builder.Services.Configure<OrderSettings>(builder.Configuration.GetSection("Orders"));
// 用服务名调用其他服务，每次请求按 Orbit 中的权重选择实例。
builder.Services.AddHttpClient("inventory").AddOrbitDiscovery("inventory");

var app = builder.Build();
// IOptionsMonitor 始终返回最新值，发布新配置后无需重启。
app.MapGet("/orders/settings", (IOptionsMonitor<OrderSettings> settings) => settings.CurrentValue);
app.MapGet("/orders/stock", (IHttpClientFactory clients, CancellationToken ct) =>
    clients.CreateClient("inventory").GetStringAsync("/stock", ct));
await app.RunAsync();
