# Orbit.Ocelot

适用于 .NET 10 和 Ocelot 25。注册单例 OrbitClient，加载 ocelot.json 并一次性绑定允许的服务。包已依赖 Orbit.Client。

For .NET 10 and Ocelot 25. Register an OrbitClient singleton, load ocelot.json and declare the allowed services together. Orbit.Client is included as a dependency.

```csharp
using Ocelot.DependencyInjection;
using Ocelot.Middleware;
using Orbit.Client.Services;
using Orbit.Ocelot;

builder.Configuration.AddJsonFile("ocelot.json");
builder.Services.AddOcelot(builder.Configuration)
    .AddOrbitDiscovery(new OrbitServiceTarget("orders"));
```

在配置文件中设置 `GlobalConfiguration.ServiceDiscoveryProvider.Type` 为 `OrbitDiscoveryProvider`，路由的 `ServiceName` 为 `orders`。构建宿主后调用 `await app.UseOcelot()`。将 `LoadBalancerOptions.Type` 设为 `OrbitWeighted` 可按实例权重分流。与 Orbit 断线时沿用最后的地址，撤销读取权限后清空。

Set `GlobalConfiguration.ServiceDiscoveryProvider.Type` to `OrbitDiscoveryProvider` and the route's `ServiceName` to `orders`. Call `await app.UseOcelot()` after building the host. Set `LoadBalancerOptions.Type` to `OrbitWeighted` to split traffic by instance weight. The gateway keeps the last addresses while disconnected from Orbit and clears them when read access is revoked.

[中文接入指南](https://github.com/smallpeanutbaby/Orbit/blob/main/docs/gateways.md) · [English guide](https://github.com/smallpeanutbaby/Orbit/blob/main/docs/gateways.en.md) · [Example](https://github.com/smallpeanutbaby/Orbit/tree/main/examples/OcelotGateway)
