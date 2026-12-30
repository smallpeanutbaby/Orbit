# Orbit.Client

面向 .NET 10 的 Orbit SDK，支持实例注册、租约续期、服务发现、配置读取和推送订阅，没有第三方依赖。使用前需要一个可访问的 Orbit 服务端。

.NET 10 SDK for Orbit: service registration, lease renewal, discovery, configuration and push subscriptions. It has no third-party dependencies. You need a running Orbit server.

```bash
dotnet add package Orbit.Client
```

## 建立连接 · Connect

```csharp
using Orbit.Client;
using Orbit.Client.Configuration;
using Orbit.Client.Services;

using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
{
    Timeout = TimeSpan.FromSeconds(5)
};
var orbit = new OrbitClient(http, [new Uri("http://127.0.0.1:8848")],
    Environment.GetEnvironmentVariable("ORBIT_TOKEN"), expectedClusterId: "default");
using var stop = new CancellationTokenSource();
var ct = stop.Token;
```

整个进程共用一个 `OrbitClient`。同一集群有多个节点时，把根地址都放进数组，读取和心跳会自动切换节点。`expectedClusterId` 必须与服务端的集群标识一致。生产环境使用 HTTPS。

Share one `OrbitClient` across the process. List every node of the cluster in the array, and reads and heartbeats fail over between them. `expectedClusterId` must match the server's cluster ID. Use HTTPS in production.

## 注册实例 · Register an instance

```csharp
var instance = new InstanceKey("orders", "127.0.0.1", 8080);
await using var lease = await orbit.Services.MaintainAsync(instance, settings: null,
    takeoverTimeout: TimeSpan.FromSeconds(45), ct);
```

开始接收请求后再注册。SDK 在后台续约，释放 `lease` 时注销。进程崩溃后用相同地址重启时，`takeoverTimeout` 是等待旧租约到期的上限。续约因权限或冲突而停止时，`lease.Completion` 会报告错误。

Register once the process accepts requests. The SDK renews the lease in the background and deregisters when `lease` is disposed. After a crash, `takeoverTimeout` limits how long a restart on the same address waits for the old lease to expire. `lease.Completion` reports the error if renewal stops because of permissions or a conflict.

## 选择实例 · Pick an instance

```csharp
using var selector = new ServiceSelector(orbit, new OrbitServiceTarget("orders"));
var endpoint = await selector.SelectAsync(ct);
Console.WriteLine(endpoint.Address);
```

`ServiceSelector` 订阅实例变化并按权重选择，由所有请求共用。连接失败时调用 `selector.ReportFailure(endpoint)`，10 秒内优先选择其他实例。与 Orbit 断线时沿用最后的列表。没有可用实例时抛出 `HttpRequestException`。

`ServiceSelector` follows instance changes and picks by weight. Share it across requests. Call `selector.ReportFailure(endpoint)` after a failed connection to prefer other instances for 10 seconds. It keeps the last list while disconnected from Orbit and throws `HttpRequestException` when no instance is available.

## 读取并订阅配置 · Read and follow configuration

```csharp
var config = new ConfigKey("orders.json");

async Task ReloadAsync()
{
    try
    {
        var current = await orbit.Configs.ReadAsync(config, ct);
        Console.WriteLine($"Revision {current.Value.Revision}: {current.Value.Content}");
    }
    catch (OrbitException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
    {
        Console.WriteLine("Configuration not found.");
    }
}

await ReloadAsync();
await foreach (var change in orbit.Configs.StreamAsync(config, ct))
    await ReloadAsync();
```

通知只含修订号，不含正文，因此每次都重新读取。灰度撤销后修订号可能减小，只能比较是否相等。订阅在断线、限流和 5xx 错误后自动重连，权限错误会抛出异常。

Notifications carry a revision, not the content, so read again each time. A revision can go down when a canary is withdrawn. Compare for equality only. The subscription reconnects after network failures, throttling and 5xx responses, and throws on permission errors.

`ConfigKey`、`InstanceKey` 和 `OrbitServiceTarget` 默认使用命名空间 `public` 和分组 `DEFAULT_GROUP`，可在参数中指定其他值。

`ConfigKey`, `InstanceKey` and `OrbitServiceTarget` default to the `public` namespace and `DEFAULT_GROUP`. Pass other values as arguments.

## 相关的包 · Related packages

- `Orbit.Extensions`：接入 `IConfiguration`、依赖注入和 `HttpClient`，推荐 ASP.NET Core 和 Worker 应用使用。For ASP.NET Core and worker apps.
- `Orbit.Yarp`、`Orbit.Ocelot`：网关的服务发现。Service discovery for gateways.
