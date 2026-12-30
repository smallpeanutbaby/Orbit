# Orbit.Yarp

适用于 .NET 10 和 YARP 2.3。注册单例 OrbitClient 后，将路由中的集群绑定到 Orbit 的服务。包已依赖 Orbit.Client。

For .NET 10 and YARP 2.3. Register an OrbitClient singleton, then bind a route's cluster to an Orbit service. Orbit.Client is included as a dependency.

```csharp
using Orbit.Client.Services;
using Orbit.Yarp;
using Yarp.ReverseProxy.Configuration;

builder.Services.AddReverseProxy().LoadFromMemory(
    [new RouteConfig { RouteId = "orders", ClusterId = "sales",
        Match = new RouteMatch { Path = "/orders/{**rest}" } }], [])
    .AddOrbitCluster("sales", new OrbitServiceTarget("orders"));
```

在构建宿主后调用 `app.MapReverseProxy()`。首次快照前集群没有可转发的实例。与 Orbit 断线时沿用最后的地址，撤销读取权限后清空。将 `LoadBalancingPolicy` 设为 `OrbitWeighted` 可按实例权重分流。
Call `app.MapReverseProxy()` after building the host. The cluster has no destinations until the initial snapshot arrives. It keeps the last addresses while disconnected from Orbit and clears them when read access is revoked. Set `LoadBalancingPolicy` to `OrbitWeighted` to split traffic by instance weight.

[中文接入指南](https://github.com/smallpeanutbaby/Orbit/blob/main/docs/gateways.md) · [English guide](https://github.com/smallpeanutbaby/Orbit/blob/main/docs/gateways.en.md) · [Example](https://github.com/smallpeanutbaby/Orbit/tree/main/examples/YarpGateway)
