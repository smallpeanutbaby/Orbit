# Orbit.Extensions

把 Orbit 接入 .NET 10 通用宿主。配置合并到 `IConfiguration` 并自动更新，实例随应用启动和退出完成注册与注销，`HttpClient` 按服务名调用其他服务。使用前需要一个可访问的 Orbit 服务端。

Orbit for the .NET 10 generic host. It merges live configuration into `IConfiguration`, registers and deregisters the instance with the application, and lets `HttpClient` call other services by name. You need a running Orbit server.

```bash
dotnet add package Orbit.Extensions
```

## 最小接入 · Quick start

`appsettings.json`：

```json
{
  "OrbitClient": {
    "Endpoints": [ "http://127.0.0.1:8848" ],
    "ClusterId": "default",
    "AppId": "orders-api"
  }
}
```

`Program.cs`：

```csharp
using Microsoft.Extensions.Options;
using Orbit.Extensions;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://*:8080");
builder.AddOrbit()
    .AddConfig("orders.json", section: "Orders")
    .AddRegistration("orders", port: 8080);
builder.Services.Configure<OrderSettings>(builder.Configuration.GetSection("Orders"));
builder.Services.AddHttpClient("inventory").AddOrbitDiscovery("inventory");

var app = builder.Build();
app.MapGet("/settings", (IOptionsMonitor<OrderSettings> settings) => settings.CurrentValue);
app.MapGet("/stock", (IHttpClientFactory clients, CancellationToken ct) =>
    clients.CreateClient("inventory").GetStringAsync("/stock", ct));
await app.RunAsync();

public sealed class OrderSettings
{
    public int MaxItems { get; set; } = 10;
}
```

在 Orbit 中发布 `orders.json`，例如 `{ "MaxItems": 20 }`，应用无需重启就会取得新值。`AddOrbit` 每个宿主调用一次，并注册单例 `OrbitClient`。

Publish `orders.json` in Orbit, for example `{ "MaxItems": 20 }`, and the app picks up new values without a restart. Call `AddOrbit` once per host. It also registers a singleton `OrbitClient`.

## 连接设置 · Connection settings

| 名称 Name | 默认值 Default | 说明 Description |
| --- | --- | --- |
| `Endpoints` | 必填 required | 同一集群的根地址，可填多个。Root addresses of one cluster |
| `Token` | | 用环境变量 `OrbitClient__Token` 注入。Supply through `OrbitClient__Token` |
| `ClusterId` | | 期望的集群标识，生产环境应填写。Expected cluster ID, recommended in production |
| `NamespaceId`、`Group` | `public`、`DEFAULT_GROUP` | 配置和注册的默认范围。Default scope for configuration and registration |
| `ClientId` | | 灰度使用的稳定标识。Stable ID for canary releases |
| `AppId` | | 应用编码，用于订阅目录。Application code shown in the subscription directory |
| `Timeout` | `00:00:05` | 一次 HTTP 往返的时限。Limit for one HTTP round trip |

## 配置 · Configuration

- 支持 `json`、`xml`、`yaml`、`properties` 和纯文本，按发布时选择的格式解析。用 `IOptionsMonitor<T>` 读取最新值，`IOptions<T>` 不会更新。
- 后添加的配置源优先，因此 Orbit 默认覆盖环境变量和命令行。需要环境变量优先时，在 `AddConfig` 之后再调用 `builder.Configuration.AddEnvironmentVariables()`。
- 必需配置在启动时缺失、无权限或无法读取，应用不会启动。`optional: true` 允许配置不存在或 Orbit 暂时不可用。
- 运行中断线、发布了无法解析的正文或误删必需配置时，应用保留当前值。
- 新值会让 `Configure<T>` 绑定的选项无法创建时，例如数字写成文字，也保留当前值并记录错误。新启动的应用仍会读到它，建议加上 `ValidateOnStart()`。

---

- Supports `json`, `xml`, `yaml`, `properties` and plain text, parsed by the format chosen at publication. Read current values through `IOptionsMonitor<T>`. `IOptions<T>` does not update.
- Later sources win, so Orbit overrides environment variables and the command line. To reverse that, call `builder.Configuration.AddEnvironmentVariables()` after `AddConfig`.
- Startup fails if a required configuration is missing, forbidden or unreadable. `optional: true` allows it to be absent or Orbit to be temporarily unavailable.
- The app keeps its current values if the connection drops, the new content cannot be parsed or a required configuration is deleted.
- It also keeps them, and logs an error, if the new values would break options bound with `Configure<T>`, such as text in place of a number. A newly started app still reads the bad value, so add `ValidateOnStart()`.

## 注册与调用 · Registration and calls

- 应用开始监听后才注册，正常退出时先注销再关闭端口。省略 `ip` 时使用本机连接 Orbit 的地址，经过 NAT 或端口映射时须指定 `ip` 和 `port`。
- 发往 `http://服务名/` 的请求每次按权重选择实例。连接无法建立时换实例重试，最多尝试三个。没有可用实例时抛出 `HttpRequestException`。
- 与 Orbit 断线时沿用最后的地址，服务间调用不中断。

---

- The instance registers once the app is listening, and deregisters before the port closes on a normal exit. Without `ip` it uses the address that reaches Orbit. Set `ip` and `port` behind NAT or port mapping.
- Each request to `http://service-name/` picks an instance by weight. If a connection cannot be established it tries another, up to three in total. With no instance available it throws `HttpRequestException`.
- While disconnected from Orbit it keeps the last addresses, so calls between services continue.

## 断网时启动 · Start while Orbit is down

```csharp
builder.AddOrbit(options => options.Snapshots = new Orbit.Client.Snapshots.SnapshotOptions("./private/orbit",
    Convert.FromBase64String(builder.Configuration["ORBIT_SNAPSHOT_KEY"]!), TimeSpan.FromDays(1)));
```

默认不在本地保存数据。启用加密快照需要 32 字节随机密钥，并填写 `ClusterId`。只在应用能接受旧数据时使用。

Nothing is stored locally by default. Encrypted snapshots need a random 32-byte key and a `ClusterId`. Enable them only if the app can run on older data.
