using Microsoft.Extensions.Options;
using Orbit.Extensions;
using OrdersApi;

// dotnet run --project examples/OrdersApi，令牌通过环境变量 OrbitClient__Token 注入。
var builder = WebApplication.CreateBuilder(args);
var port = builder.Configuration.GetValue("Port", 18080);
builder.WebHost.UseUrls($"http://127.0.0.1:{port}");

// 示例允许配置暂不存在，先用本地默认值启动。生产环境缺少配置就不能运行时，去掉 optional。
builder.AddOrbit()
    .AddConfig("orders.json", optional: true, section: "Orders")
    .AddRegistration("orders", port, ip: "127.0.0.1");
builder.Services.Configure<OrderSettings>(builder.Configuration.GetSection("Orders"));

var app = builder.Build();
// IOptionsMonitor 始终返回最新值，发布新配置后无需重启。
app.MapGet("/orders/settings", (IOptionsMonitor<OrderSettings> settings) => settings.CurrentValue);
await app.RunAsync();
