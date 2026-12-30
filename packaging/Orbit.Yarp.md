# Orbit.Yarp

用 Orbit 为 YARP 2.3 提供服务发现，适用于 .NET 10。路由和策略由网关定义，目标地址随 Orbit 自动更新。使用前需要一个可访问的 Orbit 服务端。

Orbit service discovery for YARP 2.3 on .NET 10. The gateway owns routes and policies, and destinations follow Orbit. You need a running Orbit server.

```bash
dotnet add package Orbit.Yarp
```

## 完整示例 · Complete example

```csharp
using Orbit.Client;
using Orbit.Client.Services;
using Orbit.Yarp;
using Yarp.ReverseProxy.Configuration;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSingleton(_ => new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
{
    Timeout = TimeSpan.FromSeconds(5)
});
builder.Services.AddSingleton(services => new OrbitClient(services.GetRequiredService<HttpClient>(),
    [new Uri("http://127.0.0.1:8848")], builder.Configuration["ORBIT_TOKEN"], expectedClusterId: "default"));

builder.Services.AddReverseProxy()
    .LoadFromMemory([new RouteConfig
    {
        RouteId = "orders",
        ClusterId = "sales",
        Match = new RouteMatch { Path = "/orders/{**rest}" }
    }], [])
    .AddOrbitCluster(new ClusterConfig
    {
        ClusterId = "sales",
        LoadBalancingPolicy = OrbitYarpExtensions.WeightedPolicy
    }, new OrbitServiceTarget("orders"));

var app = builder.Build();
app.MapReverseProxy();
await app.RunAsync();
```

`sales` 是 YARP 集群标识，`orders` 是 Orbit 中的服务名。路由也可以用 `LoadFromConfig` 从配置加载，`ClusterId` 对应即可。

`sales` is the YARP cluster ID and `orders` is the service name in Orbit. You can load routes with `LoadFromConfig` instead, as long as the `ClusterId` matches.

## 使用要点 · Notes

- 每个集群只绑定一次，`ClusterConfig.Destinations` 留空。用 `OrbitServiceTarget` 的参数限定命名空间、分组和可用区。
- 只转发到健康、启用且权重大于零的实例。`WeightedPolicy` 按权重分流，省略时使用 YARP 默认策略。
- 下游使用 HTTPS 时传入 `scheme: "https"`，证书须对实例地址有效。
- 取得首份实例列表前没有可转发的目标。与 Orbit 断线时沿用最后的地址，撤销读取权限后清空。断线期间下线的实例仍可能收到请求，可启用 YARP 的被动健康检查排除。

---

- Bind each cluster once and leave `ClusterConfig.Destinations` empty. Use the `OrbitServiceTarget` arguments to limit the namespace, group and zones.
- Only healthy, enabled instances with a positive weight receive traffic. `WeightedPolicy` splits traffic by weight. Without it, YARP uses its default policy.
- Pass `scheme: "https"` for HTTPS backends. The certificate must be valid for the instance address.
- There are no destinations until the first instance list arrives. While disconnected from Orbit, the gateway keeps the last addresses. It clears them when read access is revoked. An instance that stops during a disconnect may still receive requests. YARP passive health checks can exclude it.
