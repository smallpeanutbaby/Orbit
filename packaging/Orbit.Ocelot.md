# Orbit.Ocelot

用 Orbit 为 Ocelot 25 提供服务发现，适用于 .NET 10。路由由网关定义，目标地址随 Orbit 自动更新。使用前需要一个可访问的 Orbit 服务端。

Orbit service discovery for Ocelot 25 on .NET 10. The gateway owns the routes, and destinations follow Orbit. You need a running Orbit server.

```bash
dotnet add package Orbit.Ocelot
```

## 完整示例 · Complete example

`Program.cs`：

```csharp
using Ocelot.DependencyInjection;
using Ocelot.Middleware;
using Orbit.Client;
using Orbit.Client.Services;
using Orbit.Ocelot;

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddJsonFile("ocelot.json", optional: false, reloadOnChange: false);
builder.Services.AddSingleton(_ => new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
{
    Timeout = TimeSpan.FromSeconds(5)
});
builder.Services.AddSingleton(services => new OrbitClient(services.GetRequiredService<HttpClient>(),
    [new Uri("http://127.0.0.1:8848")], builder.Configuration["ORBIT_TOKEN"], expectedClusterId: "default"));
builder.Services.AddOcelot(builder.Configuration).AddOrbitDiscovery(new OrbitServiceTarget("orders"));

var app = builder.Build();
await app.UseOcelot();
await app.RunAsync();
```

项目根目录的 `ocelot.json` · `ocelot.json` in the project root：

```json
{
  "Routes": [
    {
      "UpstreamPathTemplate": "/orders/{everything}",
      "UpstreamHttpMethod": [ "GET" ],
      "DownstreamPathTemplate": "/orders/{everything}",
      "DownstreamScheme": "http",
      "ServiceName": "orders",
      "LoadBalancerOptions": { "Type": "OrbitWeighted" }
    }
  ],
  "GlobalConfiguration": {
    "ServiceDiscoveryProvider": { "Type": "OrbitDiscoveryProvider" }
  }
}
```

## 使用要点 · Notes

- `ServiceDiscoveryProvider.Type` 必须是 `OrbitDiscoveryProvider`，路由的 `ServiceName` 对应 Orbit 中的服务名。
- 多个服务一次传给 `AddOrbitDiscovery`，每个服务名只能出现一次。没有声明的服务不会收到流量。用 `OrbitServiceTarget` 的参数限定命名空间、分组和可用区。
- 只转发到健康、启用且权重大于零的实例。`OrbitWeighted` 按权重分流，也可以使用 Ocelot 的其他策略。
- 与 Orbit 断线时沿用最后的地址，撤销读取权限后清空。
- 实例无法连接时自动换一个实例，最多尝试三个，并在 10 秒内避开故障实例，对所有负载均衡策略生效。崩溃瞬间已经发出的请求仍会失败。

---

- `ServiceDiscoveryProvider.Type` must be `OrbitDiscoveryProvider`, and each route's `ServiceName` is the service name in Orbit.
- Pass all services to `AddOrbitDiscovery` in one call, each name once. Services you do not declare receive no traffic. Use the `OrbitServiceTarget` arguments to limit the namespace, group and zones.
- Only healthy, enabled instances with a positive weight receive traffic. `OrbitWeighted` splits traffic by weight. Other Ocelot policies also work.
- While disconnected from Orbit, the gateway keeps the last addresses. It clears them when read access is revoked.
- If an instance cannot be reached, the request moves to another, up to three in total, and the failed instance is avoided for 10 seconds under every load balancing policy. Requests already sent when an instance crashes still fail.
