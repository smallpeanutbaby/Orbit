# 从 NuGet 接入 YARP 或 Ocelot

**简体中文** · [English](gateways.en.md)

[首页](../README.md) · [客户端](client.md) · [测试矩阵](testing.md)

网关负责路由、认证、协议和负载均衡。Orbit 为指定服务持续提供可用的 IP 和端口。新项目若想在 ASP.NET Core 里用 C# 定义路由，可以从 YARP 示例开始。已有 Ocelot 路由的项目可直接使用 Ocelot 适配包。

## 选择一个包

以下组合通过 .NET 10 和 Orbit 服务端 0.0.6 验证。所有包使用同一客户端版本 0.0.2，可与服务端独立升级。

| 项目 | 直接引用 | 由 NuGet 带入 | 示例 |
| --- | --- | --- | --- |
| 普通应用 | `OrbitHub.Client` | 无第三方依赖 | [DemoClient](../examples/DemoClient) |
| [通用宿主应用](hosting.md) | `OrbitHub.Extensions` | OrbitHub.Client、Microsoft.Extensions 10.0.16、YamlDotNet 18.1.2 | [OrdersApi](../examples/OrdersApi/Program.cs) |
| YARP 网关 | `OrbitHub.Yarp` | OrbitHub.Client、Yarp.ReverseProxy 2.3.0 | [YarpGateway](../examples/YarpGateway/Program.cs) |
| Ocelot 网关 | `OrbitHub.Ocelot` | OrbitHub.Client、Ocelot 25.0.3、MVC NewtonsoftJson 10.0.16 | [OcelotGateway](../examples/OcelotGateway/Program.cs) |

在已有的 ASP.NET Core 项目中安装。下面演示 YARP，使用 Ocelot 时将包名换为 `OrbitHub.Ocelot`。

```bash
dotnet add package OrbitHub.Yarp --version 0.0.2
```

## 连接注册中心

两个示例都使用独立的 HTTP 连接池订阅服务，宿主退出时释放。下面是固定服务名的最小配置。将所选网关的 `using` 放在文件顶部，注册代码放在 `builder.Build()` 前。

```csharp
using Orbit.Client;
using Orbit.Client.Services;

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;
builder.Services.AddSingleton(_ => new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
{
    Timeout = TimeSpan.FromSeconds(5)
});
builder.Services.AddSingleton(sp => new OrbitClient(sp.GetRequiredService<HttpClient>(),
    [new Uri(config["ORBIT_URL"] ?? "http://127.0.0.1:8848")],
    config["ORBIT_USERNAME"], config["ORBIT_PASSWORD"], expectedClusterId: config["ORBIT_CLUSTER_ID"] ?? "default"));
var target = new OrbitServiceTarget("orders");
```

示例项目还可用 `ORBIT_NAMESPACE`、`ORBIT_GROUP` 和 `ORBIT_ZONES` 限定订阅。默认是 `public`、`DEFAULT_GROUP` 和全部可用区。多个区域用逗号分隔，如 `east,west`。`ORBIT_URL` 填一个可信的根地址。需要同集群多入口时，按[客户端指南](client.md)传入地址数组。用 `ORBIT_USERNAME` 和 `ORBIT_PASSWORD` 提供有目标服务读取权限的账号。业务请求不会携带它们。

### YARP

```csharp
using Orbit.Yarp;
using Yarp.ReverseProxy.Configuration;

builder.Services.AddReverseProxy()
    .LoadFromMemory([new RouteConfig
    {
        RouteId = "orders",
        ClusterId = "sales",
        Match = new RouteMatch { Path = "/orders/{**rest}" }
    }], [])
    .AddOrbitCluster("sales", target);

var app = builder.Build();
app.MapReverseProxy();
await app.RunAsync();
```

`sales` 是 YARP 集群标识，`orders` 是服务名。每个集群只绑定一次。可传入 `ClusterConfig` 设置代理策略，`Destinations` 留空。下游使用 HTTPS 时传入 `scheme: "https"`，确保证书对实例地址有效。

### Ocelot

```csharp
using Ocelot.DependencyInjection;
using Ocelot.Middleware;
using Orbit.Ocelot;

builder.Configuration.AddJsonFile("ocelot.json", optional: false, reloadOnChange: false);
builder.Services.AddOcelot(builder.Configuration).AddOrbitDiscovery(target);

var app = builder.Build();
await app.UseOcelot();
await app.RunAsync();
```

将 [ocelot.json](../examples/OcelotGateway/ocelot.json) 放在项目根目录。`GlobalConfiguration.ServiceDiscoveryProvider.Type` 必须是 `OrbitDiscoveryProvider`。路由用 `ServiceName` 指向 `orders`，用 `DownstreamScheme` 选择协议。给 `AddOrbitDiscovery` 一次传入全部目标，每个服务名只能绑定一个范围。未声明的服务不能接收流量。

## 按权重分流

默认只用权重排除零权重实例，流量比例由网关自己的策略决定。需要让控制台中的权重决定比例时，启用随包提供的 `OrbitWeighted` 策略。权重调整后立即生效，无需重启网关。

YARP 在集群上指定：

```csharp
builder.Services.AddReverseProxy()
    .LoadFromConfig(builder.Configuration.GetSection("ReverseProxy"))
    .AddOrbitCluster(new ClusterConfig
    {
        ClusterId = "sales",
        LoadBalancingPolicy = OrbitYarpExtensions.WeightedPolicy
    }, target);
```

Ocelot 在 `ocelot.json` 的路由中指定：

```json
"LoadBalancerOptions": { "Type": "OrbitWeighted" }
```

## 把路由也放进 Orbit

再引用 [OrbitHub.Extensions](hosting.md)，网关路由就能像其他配置一样发布、审批和回滚，发布后无需重启。它同时注册了 `OrbitClient`，可以省去上面手工创建客户端的代码。

```csharp
builder.AddOrbit().AddConfig("gateway.json");
```

YARP 把 `ReverseProxy` 配置节写入 `gateway.json`，用 `LoadFromConfig` 加载。Ocelot 把 `ocelot.json` 的完整内容发布到 Orbit，并去掉 `AddJsonFile`。路由引用的服务仍须在代码中用 `AddOrbitCluster` 或 `AddOrbitDiscovery` 声明，仅发布配置不能把流量引向未声明的服务。

## 本地验证转发与摘除

在独立的本地测试环境中，从仓库根目录分别打开四个终端。以下命令使用默认配置、Bash、Python 3 和 curl。

**1. 启动注册中心。** 保持窗口运行。

```bash
dotnet run --project src/Orbit --no-launch-profile
```

**2. 启动订单服务。** 只在回环地址提供临时目录中的测试文件。

```bash
demo=$(mktemp -d)
mkdir "$demo/orders"
printf 'orders OK\n' > "$demo/orders/ping"
python3 -m http.server 18080 --bind 127.0.0.1 --directory "$demo"
```

**3. 运行一个网关。** 下列命令二选一。

```bash
export ORBIT_USERNAME=admin ORBIT_PASSWORD="$(cat src/Orbit/data/admin-password)"
ASPNETCORE_URLS=http://127.0.0.1:5081 dotnet run --project examples/YarpGateway --no-launch-profile
```

```bash
export ORBIT_USERNAME=admin ORBIT_PASSWORD="$(cat src/Orbit/data/admin-password)"
ASPNETCORE_URLS=http://127.0.0.1:5081 dotnet run --project examples/OcelotGateway --no-launch-profile
```

**4. 注册、请求、注销。** 这里使用持久实例，无需发送心跳。等待首次订阅更新后应看到 `orders OK`。仅在本次注册成功后执行注销。

```bash
api=http://127.0.0.1:8848/api/v1/instances
auth="admin:$(cat src/Orbit/data/admin-password)"
url='http://127.0.0.1:5081/orders/ping?foo=bar'
curl -fsS -u "$auth" "$api" -H 'Content-Type: application/json' \
  -d '{"service":"orders","ip":"127.0.0.1","port":18080,"ephemeral":false}'
curl -fsS --retry 10 --retry-all-errors --retry-delay 1 "$url"
```

```bash
curl -fsS -u "$auth" -X DELETE "$api?service=orders&ip=127.0.0.1&port=18080"
curl -i "$url"
```

订阅异步更新，注销后可再请求一次。后端仍在运行，但 YARP 示例会返回 503，Ocelot 示例会返回 404。若注册后持续收到这些状态码，核对服务范围、集群、读取权限和网关日志。

## 运行边界

- [OrbitServiceTarget](../src/Orbit.Client/Services/OrbitServiceTarget.cs) 提供单次解析 `ResolveAsync` 和 SSE 订阅 `WatchAsync`。两个网关在后台接收完整列表，请求转发时读取内存中的地址。
- 只有启用、健康且权重大于零的实例可以接收请求。相同 IP 和端口只保留一份。使用 `OrbitWeighted` 策略时按权重分配流量，使用其他策略时正权重只用于筛选。
- 与 Orbit 断线时沿用最后收到的地址，业务流量不中断，重连后自动更新。重连后的 30 秒内，尚未重新注册的原有实例继续保留，避免 Orbit 重启或数据库主备切换时流量中断。
- 一个服务的全部实例突然从注册中心消失时，网关默认清空目标。开启[推空保护](client.md#推空保护)后继续使用最后收到的地址。
- Orbit 长时间不可用、后端又换了地址时，可以在[本地应急文件](override.md)中写入新地址，网关不用重启。
- 实例崩溃后，Orbit 要等租约到期才会摘除。在此期间连接失败的请求自动换一个实例，最多尝试三个，并在 10 秒内避开故障实例。此时请求尚未发出，POST 也能安全重试。崩溃瞬间已经发出的请求仍会失败。
- 机器断电时连接没有响应，两个网关都等待 3 秒后换实例。YARP 使用 `ConfigureHttpClient` 或自定义的 `IForwarderHttpClientFactory` 时以应用的设置为准，没有设置 `ConnectTimeout` 则等待 15 秒。断电前已经建立的连接不会立即报错，要等到调用方超时。
- YARP 集群没有设置 `HealthCheck.Passive` 时才使用上述 10 秒摘除，自行设置后以设置为准。会话保持的 `FailurePolicy` 为 `Return503Error` 时不换实例。
- 首次快照到达前和读取权限被撤销后，目标列表为空。`OrbitClient` 启用[加密快照](client.md)后，网关在 Orbit 不可用时重启也能使用有效期内的上次地址。
- 生产环境要为网关配置独立的访问控制，并限制谁能注册后端地址。
