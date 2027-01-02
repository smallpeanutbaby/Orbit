# OrbitHub.Extensions

把 Orbit 接入 .NET 10 通用宿主，适合 ASP.NET Core 和 Worker 应用。配置合并到 `IConfiguration` 并自动更新，实例随应用启动和退出完成注册与注销，`HttpClient` 直接用服务名调用其他服务。

Orbit for the .NET 10 generic host, for ASP.NET Core and worker apps. It merges live configuration into `IConfiguration`, registers and deregisters the instance with the application, and lets `HttpClient` call other services by name. **The English guide follows the Chinese one.**

---

# 中文说明

## 开始之前

- 一个可访问的 Orbit 服务端。下面的示例使用 `http://127.0.0.1:8848`。
- 一个 .NET 10 的 ASP.NET Core 或 Worker 项目。

```bash
dotnet add package OrbitHub.Extensions
```

包名以 `OrbitHub` 开头，代码中仍引用 `Orbit`，例如 `using Orbit.Extensions;`。

## 快速接入

**1. 在 Orbit 控制台创建配置。** 在 `public` 命名空间新建 `orders.json`，格式选 `json`，内容为 `{ "MaxItems": 20 }`。

**2. 在 `appsettings.json` 中填写连接信息。** 在控制台的“账号与授权”中为应用创建服务账号，用环境变量 `OrbitClient__Username` 和 `OrbitClient__Password` 提供它的用户名和密码，密码不要写在这里。

```json
{
  "OrbitClient": {
    "Endpoints": [ "http://127.0.0.1:8848" ],
    "ClusterId": "default",
    "AppId": "orders-api"
  }
}
```

**3. 修改 `Program.cs`。**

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

**4. 运行并查看效果。** 打开 `http://127.0.0.1:8080/settings`，看到 `{"maxItems":20}`，控制台的服务发现中出现 `orders`。在控制台把 `MaxItems` 改成 `30` 并提交，刷新页面就是新值，应用不用重启。`/stock` 演示按服务名调用，需要另有一个注册为 `inventory` 的服务。

## 连接设置

默认从 `OrbitClient` 配置节读取。`AddOrbit(options => ...)` 在配置节之后执行，可以覆盖这些值。

| 名称 | 默认值 | 说明 |
| --- | --- | --- |
| `Endpoints` | 必填 | 同一集群的根地址，可填多个，读取和心跳会自动切换节点 |
| `Username`、`Password` | 空 | 应用的服务账号，须同时填写。密码从环境变量或机密存储注入 |
| `ClusterId` | 空 | 期望的集群标识，与服务端不一致的节点会被跳过。生产环境应填写 |
| `NamespaceId`、`Group` | `public`、`DEFAULT_GROUP` | 配置和注册的默认范围，通常用命名空间区分环境 |
| `ClientId` | 空 | 灰度使用的稳定标识。没有设置它和 `Labels` 时只读取正式版 |
| `Labels` | 空 | 按标签灰度时使用，例如 `"Labels": { "region": "hz" }` |
| `AppId` | 空 | 应用中心里的应用编码，用于在订阅目录中找到这个应用 |
| `Timeout` | `00:00:05` | 一次 HTTP 往返的时限 |
| `EmptyProtection` | `false` | 订阅的实例列表突然变空时继续使用最后一份，直到出现新的实例 |

`Snapshots` 和自定义证书使用的 `Handler` 只能在代码中设置。

## 使用配置

- **读取最新值。** 使用 `IOptionsMonitor<T>`，或在每个请求内使用 `IOptionsSnapshot<T>`。`IOptions<T>` 首次读取后不再变化。
- **优先级。** 后添加的配置源优先，因此 Orbit 默认覆盖 `appsettings.json`、环境变量和命令行。需要让环境变量优先时，在 `AddConfig` 之后再调用一次 `builder.Configuration.AddEnvironmentVariables()`。
- **多项配置。** 可以多次调用 `AddConfig`，后添加的优先。`section` 把全部键放到指定的配置节下，避免互相覆盖。
- **格式。** 按发布时选择的格式解析，与键名后缀无关。

| 发布格式 | 展开方式 |
| --- | --- |
| `json`、`xml` | 与 .NET 官方配置源一致 |
| `yaml` | 单个文档，根节点为映射，支持 `<<` 合并键 |
| `properties` | 点号转换为层级，`Db.Host` 读作 `Db:Host` |
| `text`、`html` | 整段正文作为一个值，用配置键名读取 |

有语法错误的 JSON、XML、YAML 和 properties 在发布时就会被服务端拒绝。JSON 和 YAML 的根节点必须是对象或映射，否则应用无法读取。

`AddConfig` 默认要求配置存在，传入 `optional: true` 可以放宽。

| 情况 | 必需配置（默认） | `optional: true` |
| --- | --- | --- |
| 启动时配置不存在 | 终止启动 | 使用其他来源的值，创建后自动生效 |
| 启动时 Orbit 不可用 | 终止启动，有本地快照时使用快照 | 先用其他来源的值，恢复后自动生效 |
| 启动时没有权限或内容无法读取 | 终止启动 | 终止启动 |
| 运行中断线 | 保留当前值并重连 | 保留当前值并重连 |
| 运行中发布了无法读取的内容 | 保留当前值，记录错误 | 保留当前值，记录错误 |
| 运行中发布的值无法用于应用的选项 | 保留当前值，记录错误 | 保留当前值，记录错误 |
| 运行中被删除 | 保留当前值，记录警告 | 移除这些键，回到其他来源的值 |

新版本生效前，会先试算用 `Configure<T>` 或 `BindConfiguration` 绑定的选项。数字写成文字、`Validate` 不通过时，整个版本都不生效。新启动的应用仍会读到这个版本，加上 `ValidateOnStart()` 可以在启动时就发现。

日志只包含配置键、修订号和错误类型，不包含正文。

## 注册实例

- 应用开始监听后才注册，正常退出时先注销再关闭端口。异常退出后由服务端按租约回收，默认 30 秒。
- 注册在后台进行。Orbit 不可用时应用照常启动，之后每 5 秒重试一次。
- 异常退出后用相同地址重启，会等旧租约到期再注册，不会覆盖仍在运行的进程。
- 传入 `settings: new() { RemoveOnDisconnect = true }` 后多保持一条连接，进程崩溃后几秒内移除实例，重启时也不用等。需要服务端 0.0.7 或更高版本，机器断电或断网时仍按租约移除。
- 省略 `ip` 时使用本机连接 Orbit 的地址，适合容器网络和 Kubernetes Pod。`Endpoints` 写成 `127.0.0.1` 时，注册的也是 `127.0.0.1`，其他机器无法访问。经过 NAT 或端口映射时，须指定其他服务能访问的 `ip` 和 `port`。
- 同一进程可以多次调用 `AddRegistration`，例如分别公布 HTTP 和 gRPC 端口。

## 按服务名调用

命名客户端见上面的示例，类型化客户端的写法相同：

```csharp
builder.Services.AddHttpClient<InventoryClient>().AddOrbitDiscovery("inventory");
```

```csharp
public sealed class InventoryClient(HttpClient http)
{
    public Task<string> GetStockAsync(CancellationToken ct) => http.GetStringAsync("/stock", ct);
}
```

- 没有设置 `BaseAddress` 时自动使用 `http://服务名/`。只改写主机名等于服务名的请求，其余原样发送。
- 每次请求按 Orbit 中的权重选择一个健康且启用的实例，调整权重后立即生效。
- 连接无法建立时换一个实例重试，最多尝试三个，并在 10 秒内避开故障实例。此时请求还没有发出，POST 也可以安全重试。连接建立后的错误直接返回给调用方。
- 与 Orbit 断线时沿用最后收到的地址。没有可用实例时抛出 `HttpRequestException`。
- `group`、`namespaceId` 和 `zones` 参数可以限定范围。
- 使用 HTTPS 时把地址写作 `https://服务名/`，证书须对服务名有效。

## 直接使用 SDK

`AddOrbit` 会注册单例 `OrbitClient`，可以注入到业务代码中，例如读取一项不需要合并到 `IConfiguration` 的配置：

```csharp
app.MapGet("/notice", async (Orbit.Client.OrbitClient orbit, CancellationToken ct) =>
    (await orbit.Configs.GetAsync(new Orbit.Client.Configuration.ConfigKey("notice.txt"), ct)).Content);
```

## 断网时仍能启动

默认不在本地保存数据。应用能接受旧数据时，可以启用加密快照，Orbit 不可用时用上次的配置和实例列表启动。需要 32 字节随机密钥，并填写 `ClusterId`。

```csharp
builder.AddOrbit(options => options.Snapshots = new Orbit.Client.Snapshots.SnapshotOptions("./private/orbit",
    Convert.FromBase64String(builder.Configuration["ORBIT_SNAPSHOT_KEY"]!), TimeSpan.FromDays(1)));
```

密钥可以用 `openssl rand -base64 32` 生成，不要和快照放在同一个目录。最后一个参数是快照的有效期。

## 排查问题

| 现象 | 检查 |
| --- | --- |
| 启动时报错，要求配置地址 | `OrbitClient:Endpoints` 是否为空，环境变量写作 `OrbitClient__Endpoints__0` |
| 启动时提示配置不存在 | 配置键、命名空间和分组是否一致，账号是否有读取权限 |
| 发布后仍是旧值 | 是否用了 `IOptions<T>`，发布的是不是灰度版本，日志中有没有读取错误 |
| 实例已注册，其他机器连不上 | 控制台中的地址是否为 `127.0.0.1`，应用是否只监听了 `localhost` |
| 日志提示注册中断 | 状态码 401 或 403 时检查账号、密码和写入权限，409 时检查是否有另一个进程使用相同地址 |

## 相关的包

- `OrbitHub.Client`：完整的 SDK，没有第三方依赖。本包会自动带入。
- `OrbitHub.Yarp`、`OrbitHub.Ocelot`：网关的服务发现，可以和本包一起使用。

---

# English guide

## Before you start

- A running Orbit server. The examples use `http://127.0.0.1:8848`.
- A .NET 10 ASP.NET Core or worker project.

```bash
dotnet add package OrbitHub.Extensions
```

The package name starts with `OrbitHub`, while code still uses `Orbit`, for example `using Orbit.Extensions;`.

## Quick start

**1. Create the configuration in the Orbit console.** Add `orders.json` to the `public` namespace, choose the `json` format and enter `{ "MaxItems": 20 }`.

**2. Add the connection settings to `appsettings.json`.** In the console, create a service account for the application under Accounts & access. Supply its username and password through the `OrbitClient__Username` and `OrbitClient__Password` environment variables. Keep the password out of this file.

```json
{
  "OrbitClient": {
    "Endpoints": [ "http://127.0.0.1:8848" ],
    "ClusterId": "default",
    "AppId": "orders-api"
  }
}
```

**3. Update `Program.cs`.**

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

**4. Run it.** Open `http://127.0.0.1:8080/settings` to see `{"maxItems":20}`, and find `orders` under service discovery in the console. Change `MaxItems` to `30` in the console and submit it. Refresh the page to see the new value without a restart. `/stock` shows a call by service name and needs another service registered as `inventory`.

## Connection settings

Settings come from the `OrbitClient` configuration section. `AddOrbit(options => ...)` runs afterwards and can override them.

| Name | Default | Description |
| --- | --- | --- |
| `Endpoints` | Required | One or more root addresses of the same cluster. Reads and heartbeats fail over between them |
| `Username`, `Password` | Empty | The application's service account. Set both. Supply the password through an environment variable or a secret store |
| `ClusterId` | Empty | Expected cluster ID. Nodes that report another ID are skipped. Set it in production |
| `NamespaceId`, `Group` | `public`, `DEFAULT_GROUP` | Default scope for configuration and registration. Namespaces usually separate environments |
| `ClientId` | Empty | Stable ID for canary releases. Without it and `Labels`, the app reads only stable releases |
| `Labels` | Empty | Used by canaries that target labels, for example `"Labels": { "region": "hz" }` |
| `AppId` | Empty | Application code shown in the subscription directory |
| `Timeout` | `00:00:05` | Limit for one HTTP round trip |
| `EmptyProtection` | `false` | Keep the last instance list when a subscribed list suddenly becomes empty, until a new instance appears |

`Snapshots` and the `Handler` used for custom certificates can be set only in code.

## Using configuration

- **Current values.** Use `IOptionsMonitor<T>`, or `IOptionsSnapshot<T>` within a request. `IOptions<T>` never changes after the first read.
- **Precedence.** Later sources win, so by default Orbit overrides `appsettings.json`, environment variables and the command line. To give environment variables priority, call `builder.Configuration.AddEnvironmentVariables()` again after `AddConfig`.
- **Several configurations.** Call `AddConfig` more than once. Later ones win. `section` puts all keys under one configuration section, so they do not overwrite each other.
- **Formats.** Content is parsed by the format chosen at publication, whatever the key's suffix.

| Published format | How it maps to keys |
| --- | --- |
| `json`, `xml` | Same as the official .NET providers |
| `yaml` | One document with a mapping at the root. `<<` merge keys are supported |
| `properties` | Dots become levels, so `Db.Host` reads as `Db:Host` |
| `text`, `html` | The whole content is one value, read by the configuration key |

The server rejects JSON, XML, YAML and properties with syntax errors at publication. The root of JSON and YAML must be an object or mapping, or the app cannot read it.

A configuration is required by default. Pass `optional: true` to relax that.

| Situation | Required (default) | `optional: true` |
| --- | --- | --- |
| Missing at startup | Startup fails | Other sources apply. It takes effect once created |
| Orbit unavailable at startup | Startup fails unless there is a local snapshot | Other sources apply until Orbit is back |
| Forbidden or unreadable at startup | Startup fails | Startup fails |
| Connection lost while running | Keeps current values and reconnects | Keeps current values and reconnects |
| Unreadable content published while running | Keeps current values and logs an error | Keeps current values and logs an error |
| Values that do not fit the app's options published while running | Keeps current values and logs an error | Keeps current values and logs an error |
| Deleted while running | Keeps current values and logs a warning | Removes the keys, so other sources apply |

Each new revision is first tried against options bound with `Configure<T>` or `BindConfiguration`. If a number is now text or `Validate` fails, the whole revision is ignored. A newly started app still reads that revision. Add `ValidateOnStart()` to catch it at startup.

Logs contain the key, revision and error type, never the content.

## Registering the instance

- The instance registers once the app is listening, and deregisters before the port closes on a normal exit. After a crash the server removes it when its lease expires, 30 seconds by default.
- Registration runs in the background. The app starts even if Orbit is down and retries every 5 seconds.
- After a crash, a restart on the same address waits for the old lease to expire. It never replaces a process that is still running.
- With `settings: new() { RemoveOnDisconnect = true }`, one extra connection lets the registry remove the instance within seconds after a crash, and a restart does not have to wait. Requires server 0.0.7 or later. After a power or network failure the lease still applies.
- Without `ip`, the instance uses the local address that reaches Orbit, which suits container networks and Kubernetes pods. If `Endpoints` is `127.0.0.1`, the instance also registers as `127.0.0.1` and other machines cannot reach it. Behind NAT or port mapping, set the `ip` and `port` that other services can reach.
- Call `AddRegistration` more than once to publish several ports, such as HTTP and gRPC.

## Calling services by name

The quick start uses a named client. Typed clients work the same way:

```csharp
builder.Services.AddHttpClient<InventoryClient>().AddOrbitDiscovery("inventory");
```

```csharp
public sealed class InventoryClient(HttpClient http)
{
    public Task<string> GetStockAsync(CancellationToken ct) => http.GetStringAsync("/stock", ct);
}
```

- `BaseAddress` defaults to `http://service-name/`. Only requests whose host equals the service name are rewritten.
- Each request picks a healthy, enabled instance by its weight in Orbit. Weight changes apply immediately.
- If a connection cannot be established, the client tries another instance, up to three in total, and avoids the failed one for 10 seconds. The request has not been sent at that point, so retrying a POST is safe. Errors after the connection is established go to the caller.
- While disconnected from Orbit, the client keeps the last addresses. With no instance available it throws `HttpRequestException`.
- `group`, `namespaceId` and `zones` narrow the scope.
- For HTTPS, use `https://service-name/`. The certificate must be valid for the service name.

## Using the SDK directly

`AddOrbit` registers a singleton `OrbitClient` that you can inject, for example to read a configuration without merging it into `IConfiguration`:

```csharp
app.MapGet("/notice", async (Orbit.Client.OrbitClient orbit, CancellationToken ct) =>
    (await orbit.Configs.GetAsync(new Orbit.Client.Configuration.ConfigKey("notice.txt"), ct)).Content);
```

## Starting while Orbit is down

Nothing is stored locally by default. If the app can run on older data, enable encrypted snapshots to start from the last configuration and instance list. They need a random 32-byte key and a `ClusterId`.

```csharp
builder.AddOrbit(options => options.Snapshots = new Orbit.Client.Snapshots.SnapshotOptions("./private/orbit",
    Convert.FromBase64String(builder.Configuration["ORBIT_SNAPSHOT_KEY"]!), TimeSpan.FromDays(1)));
```

Generate a key with `openssl rand -base64 32` and keep it out of the snapshot directory. The last argument is how long a snapshot stays valid.

## Troubleshooting

| Symptom | Check |
| --- | --- |
| Startup asks for an address | Whether `OrbitClient:Endpoints` is empty. As an environment variable it is `OrbitClient__Endpoints__0` |
| Startup reports a missing configuration | The key, namespace and group, and whether the account can read it |
| Old values after a release | Whether the code uses `IOptions<T>`, whether the release is a canary, and whether the log shows a read error |
| Registered, but unreachable from other machines | Whether the console shows `127.0.0.1`, and whether the app listens only on `localhost` |
| The log says registration was interrupted | For status 401 or 403, the username, password and write access. For 409, whether another process uses the same address |

## Related packages

- `OrbitHub.Client`: the full SDK with no third-party dependencies. This package includes it.
- `OrbitHub.Yarp`, `OrbitHub.Ocelot`: service discovery for gateways. They work together with this package.
