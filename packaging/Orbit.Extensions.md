# Orbit.Extensions

适用于 .NET 10 通用宿主。把 Orbit 配置合并到 IConfiguration 并自动更新，注册 OrbitClient，随宿主启动和退出管理服务实例，并让 HttpClient 按服务名调用其他服务。包已依赖 Orbit.Client。

For the .NET 10 generic host. Adds live Orbit configuration to IConfiguration, registers OrbitClient, manages the service instance with the host lifetime, and lets HttpClient call other services by name. Orbit.Client is included as a dependency.

```csharp
using Orbit.Extensions;

var builder = WebApplication.CreateBuilder(args);
builder.AddOrbit()
    .AddConfig("orders.json", section: "Orders")
    .AddRegistration("orders", port: 8080);
builder.Services.AddHttpClient("inventory").AddOrbitDiscovery("inventory");
```

连接地址写在 `OrbitClient:Endpoints`，令牌通过环境变量 `OrbitClient__Token` 注入。必需配置缺失时应用不会启动，可用 `optional: true` 放宽。
Set the server addresses in `OrbitClient:Endpoints` and supply the token through `OrbitClient__Token`. Startup fails if a required configuration is missing. Pass `optional: true` to allow it.

[中文接入指南](https://github.com/smallpeanutbaby/Orbit/blob/main/docs/hosting.md) · [English guide](https://github.com/smallpeanutbaby/Orbit/blob/main/docs/hosting.en.md) · [Example](https://github.com/smallpeanutbaby/Orbit/tree/main/examples/OrdersApi)
