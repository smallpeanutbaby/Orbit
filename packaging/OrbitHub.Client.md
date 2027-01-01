# OrbitHub.Client

面向 .NET 10 的 Orbit SDK，支持实例注册、租约续期、服务发现、配置读写和推送订阅，没有第三方依赖。

.NET 10 SDK for Orbit: service registration, lease renewal, discovery, configuration and push subscriptions. It has no third-party dependencies. **The English guide follows the Chinese one.**

---

# 中文说明

## 是否需要这个包

- **ASP.NET Core 或 Worker 应用**，推荐安装 `OrbitHub.Extensions`。它会自动带入本包，并接管连接、注册和配置更新。
- **控制台、桌面程序，或需要自己控制注册和订阅的时机**，直接使用本包。

使用前需要一个可访问的 Orbit 服务端。

```bash
dotnet add package OrbitHub.Client
```

包名以 `OrbitHub` 开头，代码中仍引用 `Orbit`，例如 `using Orbit.Client;`。

## 建立连接

```csharp
using Orbit.Client;
using Orbit.Client.Configuration;
using Orbit.Client.Services;

using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
{
    Timeout = TimeSpan.FromSeconds(5)
};
var orbit = new OrbitClient(http, [new Uri("http://127.0.0.1:8848")],
    Environment.GetEnvironmentVariable("ORBIT_USERNAME"), Environment.GetEnvironmentVariable("ORBIT_PASSWORD"),
    expectedClusterId: "default");
using var stop = new CancellationTokenSource();
var ct = stop.Token;
```

后面的片段共用这里的 `orbit` 和 `ct`。

- 整个进程共用一个 `OrbitClient`，不要为每次请求新建。
- 同一集群有多个节点时，把根地址都放进数组，读取和心跳会自动切换节点。
- `expectedClusterId` 须与服务端的集群标识一致，用来防止连错环境。
- 用户名和密码是应用在 Orbit 中的服务账号，在控制台的“账号与授权”中创建。生产环境使用 HTTPS，并关闭自动重定向，避免密码被带到其他主机。
- 参与灰度时传入稳定的 `clientId`。传入 `appId` 可以在订阅目录中找到这个应用。

## 注册实例

开始接收请求后再注册，避免流量提前到达。

```csharp
var instance = new InstanceKey("orders", "127.0.0.1", 8080);
await using var lease = await orbit.Services.MaintainAsync(instance, settings: null,
    takeoverTimeout: TimeSpan.FromSeconds(45), ct);
```

- SDK 在后台续约，断线恢复后自动重新注册。释放 `lease` 时注销。
- 进程崩溃后用相同地址重启时，旧租约可能还没有到期。`takeoverTimeout` 是等待它到期的上限，应大于服务端的过期时间，默认 30 秒。省略时遇到占用会立即抛出 409。
- 续约因权限或冲突而永久停止时，`lease.Completion` 会报告错误。生产环境应监控它，并把应用标记为未就绪。
- `InstanceSettings` 可以设置权重、启用状态和业务元数据，例如 `new InstanceSettings(Weight: 2)`。

## 选择一个实例

```csharp
using var selector = new ServiceSelector(orbit, new OrbitServiceTarget("orders"));
var endpoint = await selector.SelectAsync(ct);
Console.WriteLine(endpoint.Address);
```

`ServiceSelector` 在首次选择时订阅实例变化，之后只读内存，由所有请求共用。它按权重选择健康且启用的实例。连接失败时调用 `selector.ReportFailure(endpoint)`，10 秒内优先选择其他实例。与 Orbit 断线时沿用最后的列表。没有可用实例时抛出 `HttpRequestException`。

## 订阅实例列表

需要自己维护路由表时，订阅完整列表：

```csharp
await foreach (var result in orbit.Services.StreamAsync("orders", ct: ct))
{
    if (result.IsStale)
    {
        Console.WriteLine("Disconnected. Keep or drain your routes.");
        continue;
    }
    foreach (var host in result.Value)
        Console.WriteLine($"{host.Ip}:{host.Port}");
}
```

每次交付的都是完整的可用实例列表。断线时先交付一次 `IsStale` 为 `true` 的结果，恢复后继续交付实时列表。只查询一次时使用 `DiscoverAsync`。

## 读取并订阅配置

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

通知只含修订号，不含正文，因此每次都重新读取。灰度撤销后修订号可能减小，只能比较是否相等，不能比较大小。订阅在断线、限流和 5xx 错误后自动重连，权限错误会抛出异常。

## 按模式订阅

要同时跟踪一批服务或配置，并自动发现以后新增的，用带 `*` 的名称订阅。`*` 匹配任意长度的字符。需要服务端 0.0.6 或更高版本。

```csharp
await foreach (var result in orbit.Services.StreamPatternAsync("order-*", ct: ct))
{
    if (result.IsStale) continue;
    foreach (var (service, instances) in result.Value)
        Console.WriteLine($"{service}: {instances.Count}");
}
```

每次返回全部匹配的服务，键为服务名。断线时返回一次 `IsStale` 为 `true` 的空字典。

```csharp
await foreach (var changes in orbit.Configs.StreamPatternAsync("app-*.json", ct: ct))
    foreach (var item in changes)
        Console.WriteLine(item.Deleted ? $"{item.Key} deleted" : $"{item.Key}: revision {item.Revision}");
```

第一批列出全部已有的配置，之后新建、修改和删除各通知一次。正文仍用 `ReadAsync` 读取。两者都只返回账号能读取的内容，不使用本地快照。

## 发布配置

更新时传入读取到的修订号，别人已经先改过时会被拒绝，不会覆盖对方的内容。

```csharp
try
{
    var current = await orbit.Configs.GetAsync(config, ct);
    var saved = await orbit.Configs.PutAsync(config, "{ \"MaxItems\": 30 }", "json", current.Revision, ct);
    Console.WriteLine($"Published revision {saved.Revision}");
}
catch (OrbitException ex) when (ex.Code == OrbitErrorCodes.ConfigChanged)
{
    Console.WriteLine("Someone else changed it first. Read it again before publishing.");
}
```

- `expectedRevision: 0` 表示只允许新建，省略则无条件写入。
- 设置了 `clientId` 的客户端可能读到灰度版本，发布时请使用没有设置它的客户端。
- 服务端要求审批时，直接发布会返回 409，需要在控制台提交申请。

## 处理错误

服务端返回的错误统一为 `OrbitException`。先按 `Code` 判断原因，取值见 `OrbitErrorCodes`。中间代理返回的错误没有 `Code`，此时按 `StatusCode` 处理。

| 情况 | SDK 的行为 | 应用要做什么 |
| --- | --- | --- |
| 节点无法连接、超时，或返回 502、503、504 | 读取和心跳自动切换到其他节点 | 所有节点都失败时会抛出异常，稍后重试 |
| 写入的结果不确定 | 不会自动重发 | 先查询当前状态，再决定是否重试 |
| 401、403 | 抛出异常，订阅也会停止 | 检查账号、密码和授权。更换密码后重新创建 `OrbitClient` |
| 409 | 抛出异常 | 重新读取并比较，再提交 |

异常消息只含状态码和错误码，可以写入日志。不要记录密码、配置正文或 `Detail`。

## 断网时使用本地快照

默认不在本地保存数据。应用能接受旧数据时，创建客户端时传入 `snapshots`，之后 `ReadAsync` 在 Orbit 不可用时会返回上次的结果。

```csharp
var key = Convert.FromBase64String(Environment.GetEnvironmentVariable("ORBIT_SNAPSHOT_KEY")!);
var offline = new OrbitClient(http, [new Uri("http://127.0.0.1:8848")],
    Environment.GetEnvironmentVariable("ORBIT_USERNAME"), Environment.GetEnvironmentVariable("ORBIT_PASSWORD"),
    expectedClusterId: "default",
    snapshots: new Orbit.Client.Snapshots.SnapshotOptions("./private/orbit", key, TimeSpan.FromHours(1)));
var latest = await offline.Configs.ReadAsync(config, ct);
Console.WriteLine($"Stale: {latest.IsStale}, captured at {latest.CapturedAt:O}");
```

密钥为 32 字节随机值，可以用 `openssl rand -base64 32` 生成，不要和快照放在同一个目录。最后一个参数是有效期，过期的快照不会使用。使用前检查 `IsStale` 和 `CapturedAt`。

## 命名空间和分组

`ConfigKey`、`InstanceKey` 和 `OrbitServiceTarget` 默认使用命名空间 `public` 和分组 `DEFAULT_GROUP`。需要其他范围时在参数中指定，例如 `new ConfigKey("orders.json", "staging", "shop")`。

## 相关的包

- `OrbitHub.Extensions`：接入 `IConfiguration`、依赖注入和 `HttpClient`，推荐 ASP.NET Core 和 Worker 应用使用。
- `OrbitHub.Yarp`、`OrbitHub.Ocelot`：网关的服务发现。

---

# English guide

## Do you need this package?

- **For ASP.NET Core and worker apps**, install `OrbitHub.Extensions`. It includes this package and takes care of the connection, registration and configuration updates.
- **For console and desktop apps, or to control when to register and subscribe**, use this package directly.

You need a running Orbit server.

```bash
dotnet add package OrbitHub.Client
```

The package name starts with `OrbitHub`, while code still uses `Orbit`, for example `using Orbit.Client;`.

## Connect

```csharp
using Orbit.Client;
using Orbit.Client.Configuration;
using Orbit.Client.Services;

using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
{
    Timeout = TimeSpan.FromSeconds(5)
};
var orbit = new OrbitClient(http, [new Uri("http://127.0.0.1:8848")],
    Environment.GetEnvironmentVariable("ORBIT_USERNAME"), Environment.GetEnvironmentVariable("ORBIT_PASSWORD"),
    expectedClusterId: "default");
using var stop = new CancellationTokenSource();
var ct = stop.Token;
```

The snippets below share this `orbit` and `ct`.

- Share one `OrbitClient` across the process. Do not create one per request.
- List every node of the cluster in the array. Reads and heartbeats fail over between them.
- `expectedClusterId` must match the server's cluster ID. It guards against connecting to the wrong environment.
- The username and password belong to the application's service account in Orbit. Create it in the console under Accounts & access. In production, use HTTPS and keep automatic redirects off so the password never reaches another host.
- Pass a stable `clientId` to take part in canary releases. Pass `appId` to find this app in the subscription directory.

## Register an instance

Register once the process accepts requests, so traffic does not arrive early.

```csharp
var instance = new InstanceKey("orders", "127.0.0.1", 8080);
await using var lease = await orbit.Services.MaintainAsync(instance, settings: null,
    takeoverTimeout: TimeSpan.FromSeconds(45), ct);
```

- The SDK renews the lease in the background and registers again after an outage. Disposing `lease` deregisters the instance.
- After a crash, the old lease may still be active when the process restarts on the same address. `takeoverTimeout` limits how long to wait for it to expire. Make it longer than the server's expiry, 30 seconds by default. Without it, an occupied address throws 409 immediately.
- `lease.Completion` reports the error if renewal stops for good because of permissions or a conflict. Watch it in production and mark the app as not ready.
- `InstanceSettings` sets the weight, enabled state and metadata, for example `new InstanceSettings(Weight: 2)`.

## Pick an instance

```csharp
using var selector = new ServiceSelector(orbit, new OrbitServiceTarget("orders"));
var endpoint = await selector.SelectAsync(ct);
Console.WriteLine(endpoint.Address);
```

`ServiceSelector` subscribes on first use and then reads from memory. Share it across requests. It picks healthy, enabled instances by weight. Call `selector.ReportFailure(endpoint)` after a failed connection to prefer other instances for 10 seconds. It keeps the last list while disconnected from Orbit and throws `HttpRequestException` when no instance is available.

## Follow the instance list

Subscribe to the full list if you maintain your own routing table:

```csharp
await foreach (var result in orbit.Services.StreamAsync("orders", ct: ct))
{
    if (result.IsStale)
    {
        Console.WriteLine("Disconnected. Keep or drain your routes.");
        continue;
    }
    foreach (var host in result.Value)
        Console.WriteLine($"{host.Ip}:{host.Port}");
}
```

Every result is the complete list of available instances. When the connection drops, you get one result with `IsStale` set to `true`, then live lists again after recovery. For a single query, use `DiscoverAsync`.

## Read and follow configuration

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

Notifications carry a revision, not the content, so read again each time. A revision can go down when a canary is withdrawn. Compare for equality only. The subscription reconnects after network failures, throttling and 5xx responses, and throws on permission errors.

## Subscribe by pattern

To follow many services or configurations and discover new ones automatically, subscribe to a name with `*`. It matches any number of characters. This needs server 0.0.6 or later.

```csharp
await foreach (var result in orbit.Services.StreamPatternAsync("order-*", ct: ct))
{
    if (result.IsStale) continue;
    foreach (var (service, instances) in result.Value)
        Console.WriteLine($"{service}: {instances.Count}");
}
```

Each result contains every matching service, keyed by service name. A disconnect delivers one empty dictionary with `IsStale` set to `true`.

```csharp
await foreach (var changes in orbit.Configs.StreamPatternAsync("app-*.json", ct: ct))
    foreach (var item in changes)
        Console.WriteLine(item.Deleted ? $"{item.Key} deleted" : $"{item.Key}: revision {item.Revision}");
```

The first batch lists every existing configuration. Each later creation, change or deletion is reported once. Read the content with `ReadAsync`. Both return only what the account can read and do not use local snapshots.

## Publish configuration

Pass the revision you read. If someone else has changed the configuration since, the update is rejected instead of overwriting their work.

```csharp
try
{
    var current = await orbit.Configs.GetAsync(config, ct);
    var saved = await orbit.Configs.PutAsync(config, "{ \"MaxItems\": 30 }", "json", current.Revision, ct);
    Console.WriteLine($"Published revision {saved.Revision}");
}
catch (OrbitException ex) when (ex.Code == OrbitErrorCodes.ConfigChanged)
{
    Console.WriteLine("Someone else changed it first. Read it again before publishing.");
}
```

- `expectedRevision: 0` only creates. Omitting it writes unconditionally.
- A client with a `clientId` may read a canary version. Publish with a client that has none.
- If the server requires approval, publishing directly returns 409. Submit a request in the console instead.

## Handle errors

Server errors surface as `OrbitException`. Check `Code` first against `OrbitErrorCodes`. Errors from a proxy in between have no `Code`, so fall back to `StatusCode`.

| Situation | What the SDK does | What your app should do |
| --- | --- | --- |
| A node is unreachable, times out, or returns 502, 503 or 504 | Reads and heartbeats move to another node | If every node fails it throws. Retry later |
| The outcome of a write is unknown | Never resends it | Read the current state before retrying |
| 401, 403 | Throws. Subscriptions stop too | Check the username, password and grants. Create a new `OrbitClient` after changing the password |
| 409 | Throws | Read again, compare, then submit |

Exception messages contain only the status and error code and are safe to log. Do not log passwords, configuration content or `Detail`.

## Local snapshots for outages

Nothing is stored locally by default. If your app can accept older data, pass `snapshots` when you create the client. `ReadAsync` then returns the last result while Orbit is unavailable.

```csharp
var key = Convert.FromBase64String(Environment.GetEnvironmentVariable("ORBIT_SNAPSHOT_KEY")!);
var offline = new OrbitClient(http, [new Uri("http://127.0.0.1:8848")],
    Environment.GetEnvironmentVariable("ORBIT_USERNAME"), Environment.GetEnvironmentVariable("ORBIT_PASSWORD"),
    expectedClusterId: "default",
    snapshots: new Orbit.Client.Snapshots.SnapshotOptions("./private/orbit", key, TimeSpan.FromHours(1)));
var latest = await offline.Configs.ReadAsync(config, ct);
Console.WriteLine($"Stale: {latest.IsStale}, captured at {latest.CapturedAt:O}");
```

The key is 32 random bytes. Generate one with `openssl rand -base64 32` and keep it out of the snapshot directory. The last argument is how long a snapshot stays valid. Expired snapshots are never used. Check `IsStale` and `CapturedAt` before relying on the data.

## Namespaces and groups

`ConfigKey`, `InstanceKey` and `OrbitServiceTarget` default to the `public` namespace and `DEFAULT_GROUP`. Pass other values as arguments, for example `new ConfigKey("orders.json", "staging", "shop")`.

## Related packages

- `OrbitHub.Extensions`: `IConfiguration`, dependency injection and `HttpClient` integration for ASP.NET Core and worker apps.
- `OrbitHub.Yarp`, `OrbitHub.Ocelot`: service discovery for gateways.
