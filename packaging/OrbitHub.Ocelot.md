# OrbitHub.Ocelot

用 Orbit 为 Ocelot 25 提供服务发现，适用于 .NET 10。路由由网关定义，下游地址随 Orbit 中的实例自动更新。

Orbit service discovery for Ocelot 25 on .NET 10. The gateway owns the routes, and downstream addresses follow the instances in Orbit. **The English guide follows the Chinese one.**

---

# 中文说明

## 安装

使用前需要一个可访问的 Orbit 服务端。推荐同时安装 `OrbitHub.Extensions`，由它建立连接。

```bash
dotnet add package OrbitHub.Ocelot
dotnet add package OrbitHub.Extensions
```

包名以 `OrbitHub` 开头，代码中仍引用 `Orbit`，例如 `using Orbit.Ocelot;`。

## 完整示例

网关监听 5081 端口，把 `/orders/` 开头的 GET 请求转发给 Orbit 中的 `orders` 服务。

`appsettings.json`：

```json
{
  "OrbitClient": {
    "Endpoints": [ "http://127.0.0.1:8848" ],
    "ClusterId": "default",
    "AppId": "gateway"
  }
}
```

项目根目录的 `ocelot.json`：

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

`Program.cs`：

```csharp
using Ocelot.DependencyInjection;
using Ocelot.Middleware;
using Orbit.Client.Services;
using Orbit.Extensions;
using Orbit.Ocelot;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://*:5081");
builder.Configuration.AddJsonFile("ocelot.json", optional: false, reloadOnChange: false);
builder.AddOrbit();
builder.Services.AddOcelot(builder.Configuration).AddOrbitDiscovery(new OrbitServiceTarget("orders"));

var app = builder.Build();
await app.UseOcelot();
await app.RunAsync();
```

用环境变量 `OrbitClient__Username` 和 `OrbitClient__Password` 提供有读取权限的服务账号，业务请求不会携带它们。

启动后请求 `http://127.0.0.1:5081/orders/…`，网关会转发到 `orders` 的某个可用实例。实例上线、下线或调整权重后立即生效，不用重启网关。

## 三处名称须对应

| 位置 | 值 |
| --- | --- |
| `GlobalConfiguration.ServiceDiscoveryProvider.Type` | 固定为 `OrbitDiscoveryProvider` |
| 路由的 `ServiceName` | Orbit 中的服务名，区分大小写 |
| `AddOrbitDiscovery` 的参数 | 每个会被路由使用的服务都要声明 |

没有声明的服务不会收到流量，仅修改 `ocelot.json` 不能把请求引向新的服务。

## 绑定多个服务

一次传入全部服务，每个服务名只能出现一次。`AddOrbitDiscovery` 只能调用一次。

```csharp
builder.Services.AddOcelot(builder.Configuration).AddOrbitDiscovery(
    new OrbitServiceTarget("orders"),
    new OrbitServiceTarget("inventory", "production", zones: ["east"]));
```

`OrbitServiceTarget` 的参数依次为服务名、命名空间、分组和可用区，默认是 `public`、`DEFAULT_GROUP` 和全部可用区。

## 权重和健康状态

- 只转发到健康、启用且权重大于零的实例。
- `LoadBalancerOptions.Type` 设为 `OrbitWeighted` 时按控制台中的权重分流。也可以使用 Ocelot 的其他策略，此时权重只用来排除权重为零的实例。

## 实例故障时

- 实例崩溃后，Orbit 要等租约到期才会摘除，默认 15 秒内仍会列为可用。在此期间连接失败的请求自动换一个实例，最多尝试三个，并在 10 秒内避开故障实例。此时请求还没有发出，POST 也可以安全重试。
- 崩溃瞬间已经发出的请求仍会失败，由调用方决定是否重试。
- 所有负载均衡策略都适用。机器断电时等待连接 3 秒后换实例。

## 与 Orbit 断线时

- 沿用最后收到的地址，业务流量不中断，重连后自动更新。重连后的 30 秒内保留尚未重新注册的原有实例。
- 全部实例突然从注册中心消失时默认清空地址。设置 `OrbitClient:EmptyProtection` 为 `true` 后继续使用最后收到的地址，整个服务确实下线时也会如此。
- 账号的读取权限被撤销后，下游地址会清空。

## 不使用 OrbitHub.Extensions

自己注册一个单例 `OrbitClient`，代替 `builder.AddOrbit()`，其余代码不变：

```csharp
builder.Services.AddSingleton(_ => new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
{
    Timeout = TimeSpan.FromSeconds(5)
});
builder.Services.AddSingleton(services => new Orbit.Client.OrbitClient(services.GetRequiredService<HttpClient>(),
    [new Uri("http://127.0.0.1:8848")], builder.Configuration["ORBIT_USERNAME"],
    builder.Configuration["ORBIT_PASSWORD"], expectedClusterId: "default"));
```

## 排查问题

| 现象 | 检查 |
| --- | --- |
| 返回 404 | 路径和请求方法是否匹配路由。服务没有可用实例或没有声明时，Ocelot 也返回 404 |
| 返回 502 | 网关能否访问实例的地址和端口，`DownstreamScheme` 是否正确 |
| 启动时提示已配置服务发现 | `AddOrbitDiscovery` 是否调用了多次 |

---

# English guide

## Install

You need a running Orbit server. Install `OrbitHub.Extensions` as well and let it set up the connection.

```bash
dotnet add package OrbitHub.Ocelot
dotnet add package OrbitHub.Extensions
```

The package name starts with `OrbitHub`, while code still uses `Orbit`, for example `using Orbit.Ocelot;`.

## Complete example

The gateway listens on port 5081 and forwards GET requests under `/orders/` to the `orders` service in Orbit.

`appsettings.json`:

```json
{
  "OrbitClient": {
    "Endpoints": [ "http://127.0.0.1:8848" ],
    "ClusterId": "default",
    "AppId": "gateway"
  }
}
```

`ocelot.json` in the project root:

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

`Program.cs`:

```csharp
using Ocelot.DependencyInjection;
using Ocelot.Middleware;
using Orbit.Client.Services;
using Orbit.Extensions;
using Orbit.Ocelot;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://*:5081");
builder.Configuration.AddJsonFile("ocelot.json", optional: false, reloadOnChange: false);
builder.AddOrbit();
builder.Services.AddOcelot(builder.Configuration).AddOrbitDiscovery(new OrbitServiceTarget("orders"));

var app = builder.Build();
await app.UseOcelot();
await app.RunAsync();
```

Supply a service account with read access through the `OrbitClient__Username` and `OrbitClient__Password` environment variables. Proxied requests never carry them.

Request `http://127.0.0.1:5081/orders/…` and the gateway forwards it to an available `orders` instance. Instances that start, stop or change weight take effect immediately without a gateway restart.

## Three names must line up

| Where | Value |
| --- | --- |
| `GlobalConfiguration.ServiceDiscoveryProvider.Type` | Always `OrbitDiscoveryProvider` |
| The route's `ServiceName` | The service name in Orbit, case-sensitive |
| Arguments of `AddOrbitDiscovery` | Every service that a route uses |

Services you do not declare receive no traffic. Editing `ocelot.json` alone cannot send requests to a new service.

## Bind several services

Pass all services in one call, each name once. `AddOrbitDiscovery` can be called only once.

```csharp
builder.Services.AddOcelot(builder.Configuration).AddOrbitDiscovery(
    new OrbitServiceTarget("orders"),
    new OrbitServiceTarget("inventory", "production", zones: ["east"]));
```

`OrbitServiceTarget` takes the service, namespace, group and zones. They default to `public`, `DEFAULT_GROUP` and all zones.

## Weights and health

- Only healthy, enabled instances with a positive weight receive traffic.
- Set `LoadBalancerOptions.Type` to `OrbitWeighted` to split traffic by the weights set in the console. Other Ocelot policies also work, and weights then only exclude instances set to zero.

## When an instance fails

- After an instance crashes, Orbit keeps listing it as available until its lease lapses, 15 seconds by default. Until then, a request that cannot connect moves to another instance, up to three in total, and the failed instance is avoided for 10 seconds. The request has not been sent at that point, so POST is safe to retry too.
- Requests already sent at the moment of the crash still fail. The caller decides whether to retry.
- This applies to every load balancing policy. If a machine loses power, the gateway moves on after waiting 3 seconds for the connection.

## When Orbit is unreachable

- The gateway keeps the last addresses, so traffic continues. It updates again after reconnecting, and keeps instances that have not registered again for 30 seconds.
- Addresses are cleared by default when every instance suddenly disappears from the registry. Set `OrbitClient:EmptyProtection` to `true` to keep the last received addresses, which also applies when the whole service is really taken offline.
- Downstream addresses are cleared when the account loses read access.

## Without OrbitHub.Extensions

Register a singleton `OrbitClient` yourself instead of calling `builder.AddOrbit()`. Everything else stays the same:

```csharp
builder.Services.AddSingleton(_ => new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
{
    Timeout = TimeSpan.FromSeconds(5)
});
builder.Services.AddSingleton(services => new Orbit.Client.OrbitClient(services.GetRequiredService<HttpClient>(),
    [new Uri("http://127.0.0.1:8848")], builder.Configuration["ORBIT_USERNAME"],
    builder.Configuration["ORBIT_PASSWORD"], expectedClusterId: "default"));
```

## Troubleshooting

| Symptom | Check |
| --- | --- |
| 404 | Whether the path and method match the route. Ocelot also returns 404 when the service has no available instance or is not declared |
| 502 | Whether the gateway can reach the instance's address and port, and whether `DownstreamScheme` is right |
| Startup reports that service discovery is already configured | Whether `AddOrbitDiscovery` is called more than once |
