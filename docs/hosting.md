# 用 IConfiguration 和依赖注入接入 Orbit

**简体中文** · [English](hosting.en.md)

[首页](../README.md) · [C# 客户端](client.md) · [配置发布](releases.md) · [示例源码](../examples/OrdersApi/Program.cs)

`OrbitHub.Extensions` 适合 ASP.NET Core 和 Worker 应用。引用后，Orbit 中的配置会合并到 `IConfiguration`，发布新版本后 `IOptionsMonitor` 自动取得新值，应用实例随宿主启动和退出完成注册与注销，`HttpClient` 可以直接用服务名调用其他服务。只需要 SDK 时继续使用零依赖的 [OrbitHub.Client](client.md)。

## 安装

在自己的 .NET 10 项目中安装。

```bash
dotnet add package OrbitHub.Extensions --version 0.0.2
```

## 最小接入

在 `appsettings.json` 中填写连接信息，应用的用户名和密码用环境变量 `OrbitClient__Username` 和 `OrbitClient__Password` 注入。账号在控制台的 **账号与授权** 中[创建](identity.md)。

```json
{
  "OrbitClient": {
    "Endpoints": [ "http://127.0.0.1:8848" ],
    "ClusterId": "default",
    "NamespaceId": "public",
    "AppId": "orders-api"
  }
}
```

```csharp
using Orbit.Extensions;

var builder = WebApplication.CreateBuilder(args);
builder.AddOrbit()
    .AddConfig("orders.json", section: "Orders")
    .AddRegistration("orders", port: 8080);
builder.Services.Configure<OrderSettings>(builder.Configuration.GetSection("Orders"));
```

`AddOrbit` 还会注册单例 `OrbitClient`，可在业务代码中注入，也可直接供 [OrbitHub.Yarp 和 OrbitHub.Ocelot](gateways.md) 使用。每个宿主调用一次。

## 连接设置

| 名称 | 默认值 | 说明 |
| --- | --- | --- |
| `Endpoints` | 无，必填 | 同一集群的根地址，可填多个 |
| `Username`、`Password` | 空 | 应用的服务账号，须同时填写。密码从环境变量或机密存储注入 |
| `ClusterId` | 空 | 期望的集群标识，生产环境应填写 |
| `NamespaceId`、`Group` | `public`、`DEFAULT_GROUP` | 配置和注册共用的默认范围，通常用命名空间区分环境 |
| `ClientId` | 空 | [灰度分桶](releases.md)的稳定标识，未设置它和 `Labels` 时只读取正式版 |
| `Labels` | 空 | [灰度标签](releases.md#指定-ip-或标签)，例如 `"Labels": { "region": "hz" }`，环境变量写作 `OrbitClient__Labels__region=hz` |
| `AppId` | 空 | 应用中心编码，用于订阅目录 |
| `Timeout` | 5 秒 | 一次 HTTP 往返的时限 |
| `EmptyProtection` | `false` | [推空保护](client.md#推空保护)。订阅的实例列表突然变空时继续使用最后一份，直到出现新的实例 |
| `OverrideFile` | 空 | [本地应急文件](override.md)的路径。Orbit 不可用时，在文件中写入地址和配置并打开开关，应用不用重启就改用其中的内容 |

`AddOrbit(options => ...)` 在配置节之后执行，可覆盖这些值。`Snapshots` 和自定义证书使用的 `Handler` 只能在代码中设置。

## 配置如何生效

- **优先级**　后添加的配置源覆盖先添加的，因此 Orbit 默认覆盖 `appsettings.json`、环境变量和命令行。需要让环境变量优先时，在 `AddConfig` 之后再调用一次 `builder.Configuration.AddEnvironmentVariables()`。
- **读取最新值**　使用 `IOptionsMonitor<T>`，或在每个请求内使用 `IOptionsSnapshot<T>`。`IOptions<T>` 在首次读取后不再变化。
- **格式**　按发布时选择的格式解析，与键名后缀无关。

| 发布格式 | 展开方式 |
| --- | --- |
| `json`、`xml` | 与 .NET 官方配置源一致 |
| `yaml` | 单个文档，根节点为映射，键为标量，支持 `<<` 合并键。别名只能引用前文定义的锚点 |
| `properties` | 点号转换为层级，`Db.Host` 读作 `Db:Host`。键中需要保留点号时写作 `\.` |
| `text`、`html` | 整段正文作为一个值，用配置键名读取 |

| 发生的情况 | 必需配置（默认） | `optional: true` |
| --- | --- | --- |
| 启动时不存在 | 终止启动 | 使用其他来源的值，创建后自动生效 |
| 启动时 Orbit 不可用 | 有本地快照时使用快照，否则终止启动 | 有本地快照时使用快照，否则先用其他来源的值，恢复后自动生效 |
| 启动时无权限或正文无法展开 | 终止启动 | 终止启动 |
| 运行中断线 | 保留当前值并重连 | 保留当前值并重连 |
| 运行中发布了无法展开的正文 | 保留当前值，记录错误 | 保留当前值，记录错误 |
| 运行中发布的值无法用于应用的选项 | 保留当前值，记录错误 | 保留当前值，记录错误 |
| 运行中被删除 | 保留当前值，记录警告。重启后会终止启动 | 移除这些键，回到其他来源的值 |

新版本生效前，会先用它试算应用中随配置更新的选项，即通过 `services.Configure<T>(配置节)` 或 `BindConfiguration` 绑定的类型。数字写成文字、`Validate` 不通过等情况会让选项无法创建，此时整个版本都不生效，日志列出选项类型和有变化的键。选项同时依赖两项配置时，先到的一项可能被拒绝，另一项生效后会自动重试。

- 服务端不了解应用的类型，发布本身仍会成功。请先在测试环境或用[灰度](releases.md)确认。
- 新启动的应用会读到有问题的值。加上 `ValidateOnStart()` 可让它在启动时报错，而不是在处理请求时出错。
- 直接用 `configuration["键"]` 或 `GetValue` 读取的值不在检查范围内。

每项配置占用一条 SSE 连接。日志包含配置键、修订号和错误类型，不包含正文。

## 断网时仍能启动

默认不落盘。应用能接受旧配置时，启用[加密快照](client.md)，并为 `ClusterId` 赋值。

```csharp
builder.AddOrbit(options => options.Snapshots = new SnapshotOptions(
    "./private/orbit",
    Convert.FromBase64String(builder.Configuration["ORBIT_SNAPSHOT_KEY"]!),
    TimeSpan.FromDays(1)));
```

## 实例注册

- 所有托管服务启动后才注册，此时 Kestrel 已开始监听。正常退出时先注销，再关闭端口。进程异常退出后由服务端按租约回收。
- 注册在后台进行，Orbit 不可用时应用照常启动，失败后每 5 秒重试一次。异常退出后用相同地址重启时，会等旧租约到期再注册，默认最多约 30 秒，不会覆盖仍在续约的进程。
- 传入 `settings: new() { RemoveOnDisconnect = true }`，进程崩溃后注册中心[在几秒内移除实例](discovery.md#进程崩溃后立即移除)，在原地址重启也不用等待。
- 省略 `ip` 时使用本机连接 Orbit 的出站地址，适合容器网络和 Kubernetes Pod。经过 NAT 或端口映射时，需要明确指定其他服务能访问的 `ip` 和 `port`。
- 同一进程可多次调用 `AddRegistration`，例如分别公布 HTTP 和 gRPC 端口。

## 按服务名调用其他服务

```csharp
builder.AddOrbit();
builder.Services.AddHttpClient("inventory").AddOrbitDiscovery("inventory");

app.MapGet("/stock", (IHttpClientFactory clients, CancellationToken ct) =>
    clients.CreateClient("inventory").GetStringAsync("/stock", ct));
```

也可以用于类型化客户端，例如 `AddHttpClient<InventoryClient>().AddOrbitDiscovery("inventory")`。没有设置 `BaseAddress` 时自动使用 `http://服务名/`。

- **选择实例**　每次请求按 Orbit 中的权重选择一个健康且启用的实例，调整权重后立即生效。同一服务的所有客户端共用一条订阅。`group`、`namespaceId` 和 `zones` 可以限定范围。
- **实例故障**　连接无法建立时换一个实例重试，最多尝试三个，并在 10 秒内避开故障实例。此时请求尚未发出，因此 POST 也能安全重试。连接建立后的错误直接返回给调用方。没有设置 `ConnectTimeout` 时使用 3 秒。
- **Orbit 不可用**　沿用最后收到的列表，服务间调用不受影响。重连后的 30 秒内继续保留尚未重新注册的原有实例。读取权限被撤销时立即清空。启用[加密快照](#断网时仍能启动)后，重启的应用也能找到上次的实例。
- **没有可用实例**　抛出 `HttpRequestException`，可由现有的重试或降级策略处理。
- **HTTPS**　地址写作 `https://服务名/`，证书须对服务名有效。证书使用其他域名时，用 `DefaultRequestHeaders.Host` 指定。
- **其他地址**　只改写主机名等于服务名的请求，其余原样发送。服务名须能用作主机名。

自定义协议和长连接可以直接使用 [ServiceSelector](client.md) 选择地址。

## 不使用通用宿主

控制台程序可以把现有客户端直接加到 `ConfigurationBuilder`。客户端和 `HttpClient` 由调用方释放。

```csharp
using var configuration = (ConfigurationRoot)new ConfigurationBuilder()
    .AddJsonFile("appsettings.json", optional: true)
    .AddOrbit(orbit, new ConfigKey("orders.json"), section: "Orders")
    .Build();
```

## 验收

```bash
dotnet build Orbit.slnx -c Release
dotnet test tests/Orbit.UnitTests -c Release --no-build --filter "FullyQualifiedName~Orbit.UnitTests.Extensions"
python3 -B tests/hosting.py
```

[单元测试](../tests/Orbit.UnitTests/Extensions)覆盖格式、快照、服务调用和故障处理。[进程测试](../tests/hosting.py)启动真实服务端和[示例应用](../examples/OrdersApi)，检查热更新、删除、断线恢复、退出注销，以及按服务名调用时的权重和故障切换。
