# OrbitHub.Yarp

用 Orbit 为 YARP 2.3 提供服务发现，适用于 .NET 10。路由和策略由网关定义，目标地址随 Orbit 中的实例自动更新。

Orbit service discovery for YARP 2.3 on .NET 10. The gateway owns routes and policies, and destinations follow the instances in Orbit. **The English guide follows the Chinese one.**

---

# 中文说明

## 安装

使用前需要一个可访问的 Orbit 服务端。推荐同时安装 `OrbitHub.Extensions`，由它建立连接。

```bash
dotnet add package OrbitHub.Yarp
dotnet add package OrbitHub.Extensions
```

包名以 `OrbitHub` 开头，代码中仍引用 `Orbit`，例如 `using Orbit.Yarp;`。

## 完整示例

网关监听 5081 端口，把 `/orders/` 开头的请求转发给 Orbit 中的 `orders` 服务。

`appsettings.json`：

```json
{
  "OrbitClient": {
    "Endpoints": [ "http://127.0.0.1:8848" ],
    "ClusterId": "default",
    "AppId": "gateway"
  },
  "ReverseProxy": {
    "Routes": {
      "orders": {
        "ClusterId": "sales",
        "Match": { "Path": "/orders/{**rest}" }
      }
    }
  }
}
```

`Program.cs`：

```csharp
using Orbit.Client.Services;
using Orbit.Extensions;
using Orbit.Yarp;
using Yarp.ReverseProxy.Configuration;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://*:5081");
builder.AddOrbit();
builder.Services.AddReverseProxy()
    .LoadFromConfig(builder.Configuration.GetSection("ReverseProxy"))
    .AddOrbitCluster(new ClusterConfig
    {
        ClusterId = "sales",
        LoadBalancingPolicy = OrbitYarpExtensions.WeightedPolicy
    }, new OrbitServiceTarget("orders"));

var app = builder.Build();
app.MapReverseProxy();
await app.RunAsync();
```

`sales` 是 YARP 集群标识，路由通过它找到目标。`orders` 是 Orbit 中的服务名。用环境变量 `OrbitClient__Username` 和 `OrbitClient__Password` 提供有读取权限的服务账号，业务请求不会携带它们。

启动后请求 `http://127.0.0.1:5081/orders/…`，网关会转发到 `orders` 的某个可用实例。实例上线、下线或调整权重后立即生效，不用重启网关。

## 绑定多个服务

每个集群调用一次 `AddOrbitCluster`。不需要设置策略时，第一个参数可以直接写集群标识。

```csharp
builder.Services.AddReverseProxy()
    .LoadFromConfig(builder.Configuration.GetSection("ReverseProxy"))
    .AddOrbitCluster("sales", new OrbitServiceTarget("orders"))
    .AddOrbitCluster("warehouse", new OrbitServiceTarget("inventory", "production", zones: ["east"]), scheme: "https");
```

- `ClusterConfig.Destinations` 须留空，由 Orbit 填写。其他 YARP 策略照常设置。
- `OrbitServiceTarget` 的参数依次为服务名、命名空间、分组和可用区，默认是 `public`、`DEFAULT_GROUP` 和全部可用区。
- 下游使用 HTTPS 时传入 `scheme: "https"`，证书须对实例地址有效。

## 权重和健康状态

- 只转发到健康、启用且权重大于零的实例。
- `OrbitYarpExtensions.WeightedPolicy` 按控制台中的权重分流。省略时使用 YARP 的默认策略，权重只用来排除权重为零的实例。

## 实例故障时

- 实例崩溃后，Orbit 要等租约到期才会摘除，默认 15 秒内仍会列为可用。在此期间连接失败的请求自动换一个实例，最多尝试三个，并在 10 秒内避开故障实例。此时请求还没有发出，POST 也可以安全重试。
- 崩溃瞬间已经发出的请求仍会失败，由调用方决定是否重试。
- 机器断电时连接没有响应，等待 3 秒后换实例。用 `ConfigureHttpClient` 定制过连接时以应用的设置为准，请同时设置 `ConnectTimeout`，否则 YARP 会等待 15 秒。
- 设置 `HealthCheck.Passive` 可改用自己的摘除策略。会话保持的 `FailurePolicy` 为 `Return503Error` 时不换实例。

## 与 Orbit 断线时

- 沿用最后收到的地址，业务流量不中断，重连后自动更新。重连后的 30 秒内保留尚未重新注册的原有实例。
- 全部实例突然从注册中心消失时默认清空地址。设置 `OrbitClient:EmptyProtection` 为 `true` 后继续使用最后收到的地址，整个服务确实下线时也会如此。
- 启动后还没有取得实例列表时，没有可转发的目标，返回 503。
- 账号的读取权限被撤销后，目标地址会清空。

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
| 返回 404 | 请求路径是否匹配路由的 `Match` |
| 返回 503 | 控制台中该服务是否有可用实例，命名空间、分组和可用区是否一致 |
| 返回 502 | 网关能否访问实例的地址和端口，`scheme` 是否正确 |
| 启动时提示集群重复绑定 | 同一个集群标识只能调用一次 `AddOrbitCluster` |

---

# English guide

## Install

You need a running Orbit server. Install `OrbitHub.Extensions` as well and let it set up the connection.

```bash
dotnet add package OrbitHub.Yarp
dotnet add package OrbitHub.Extensions
```

The package name starts with `OrbitHub`, while code still uses `Orbit`, for example `using Orbit.Yarp;`.

## Complete example

The gateway listens on port 5081 and forwards requests under `/orders/` to the `orders` service in Orbit.

`appsettings.json`:

```json
{
  "OrbitClient": {
    "Endpoints": [ "http://127.0.0.1:8848" ],
    "ClusterId": "default",
    "AppId": "gateway"
  },
  "ReverseProxy": {
    "Routes": {
      "orders": {
        "ClusterId": "sales",
        "Match": { "Path": "/orders/{**rest}" }
      }
    }
  }
}
```

`Program.cs`:

```csharp
using Orbit.Client.Services;
using Orbit.Extensions;
using Orbit.Yarp;
using Yarp.ReverseProxy.Configuration;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://*:5081");
builder.AddOrbit();
builder.Services.AddReverseProxy()
    .LoadFromConfig(builder.Configuration.GetSection("ReverseProxy"))
    .AddOrbitCluster(new ClusterConfig
    {
        ClusterId = "sales",
        LoadBalancingPolicy = OrbitYarpExtensions.WeightedPolicy
    }, new OrbitServiceTarget("orders"));

var app = builder.Build();
app.MapReverseProxy();
await app.RunAsync();
```

`sales` is the YARP cluster ID that routes refer to. `orders` is the service name in Orbit. Supply a service account with read access through the `OrbitClient__Username` and `OrbitClient__Password` environment variables. Proxied requests never carry them.

Request `http://127.0.0.1:5081/orders/…` and the gateway forwards it to an available `orders` instance. Instances that start, stop or change weight take effect immediately without a gateway restart.

## Bind several services

Call `AddOrbitCluster` once per cluster. If you need no policies, pass the cluster ID as the first argument.

```csharp
builder.Services.AddReverseProxy()
    .LoadFromConfig(builder.Configuration.GetSection("ReverseProxy"))
    .AddOrbitCluster("sales", new OrbitServiceTarget("orders"))
    .AddOrbitCluster("warehouse", new OrbitServiceTarget("inventory", "production", zones: ["east"]), scheme: "https");
```

- Leave `ClusterConfig.Destinations` empty. Orbit fills it in. Set other YARP policies as usual.
- `OrbitServiceTarget` takes the service, namespace, group and zones. They default to `public`, `DEFAULT_GROUP` and all zones.
- Pass `scheme: "https"` for HTTPS backends. The certificate must be valid for the instance address.

## Weights and health

- Only healthy, enabled instances with a positive weight receive traffic.
- `OrbitYarpExtensions.WeightedPolicy` splits traffic by the weights set in the console. Without it, YARP uses its default policy, and weights only exclude instances set to zero.

## When an instance fails

- After an instance crashes, Orbit keeps listing it as available until its lease lapses, 15 seconds by default. Until then, a request that cannot connect moves to another instance, up to three in total, and the failed instance is avoided for 10 seconds. The request has not been sent at that point, so POST is safe to retry too.
- Requests already sent at the moment of the crash still fail. The caller decides whether to retry.
- If a machine loses power, connections get no response, and the request moves to another instance after 3 seconds. If you customize connections with `ConfigureHttpClient`, your settings apply. Set `ConnectTimeout` there too, or YARP waits 15 seconds.
- Set `HealthCheck.Passive` to use your own exclusion policy. With session affinity and a `FailurePolicy` of `Return503Error`, requests stay on their instance.

## When Orbit is unreachable

- The gateway keeps the last addresses, so traffic continues. It updates again after reconnecting, and keeps instances that have not registered again for 30 seconds.
- Until the first instance list arrives there are no destinations, and requests return 503.
- Addresses are cleared by default when every instance suddenly disappears from the registry. Set `OrbitClient:EmptyProtection` to `true` to keep the last received addresses, which also applies when the whole service is really taken offline.
- Destinations are cleared when the account loses read access.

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
| 404 | Whether the request path matches the route's `Match` |
| 503 | Whether the service has available instances in the console, and whether the namespace, group and zones match |
| 502 | Whether the gateway can reach the instance's address and port, and whether `scheme` is right |
| Startup reports a duplicate cluster | Each cluster ID can be passed to `AddOrbitCluster` only once |
