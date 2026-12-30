# 用 IConfiguration 和依赖注入接入 Orbit

**简体中文** · [English](hosting.en.md)

[首页](../README.md) · [C# 客户端](client.md) · [配置发布](releases.md) · [示例源码](../examples/OrdersApi/Program.cs)

`Orbit.Extensions` 适合 ASP.NET Core 和 Worker 应用。引用后，Orbit 中的配置会合并到 `IConfiguration`，发布新版本后 `IOptionsMonitor` 自动取得新值，应用实例随宿主启动和退出完成注册与注销。只需要 SDK 时继续使用零依赖的 [Orbit.Client](client.md)。

## 安装

在仓库根目录生成本地包，再到自己的 .NET 10 项目中引用。

```bash
dotnet pack Orbit.slnx -c Release -o ./artifacts/packages
```

```bash
dotnet nuget add source /absolute/path/to/Orbit/artifacts/packages --name orbit-local
dotnet add package Orbit.Extensions --version 0.6.0
```

## 最小接入

在 `appsettings.json` 中填写连接信息，令牌用环境变量 `OrbitClient__Token` 注入。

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

`AddOrbit` 还会注册单例 `OrbitClient`，可在业务代码中注入，也可直接供 [Orbit.Yarp 和 Orbit.Ocelot](gateways.md) 使用。每个宿主调用一次。

## 连接设置

| 名称 | 默认值 | 说明 |
| --- | --- | --- |
| `Endpoints` | 无，必填 | 同一集群的根地址，可填多个 |
| `Token` | 空 | Bearer 令牌原值，从环境变量或机密存储注入 |
| `ClusterId` | 空 | 期望的集群标识，生产环境应填写 |
| `NamespaceId`、`Group` | `public`、`DEFAULT_GROUP` | 配置和注册共用的默认范围，通常用命名空间区分环境 |
| `ClientId` | 空 | [灰度分桶](releases.md)的稳定标识，省略时只读取正式版 |
| `AppId` | 空 | 应用中心编码，用于订阅目录 |
| `Timeout` | 5 秒 | 一次 HTTP 往返的时限 |

`AddOrbit(options => ...)` 在配置节之后执行，可覆盖这些值。`Snapshots` 和自定义证书使用的 `Handler` 只能在代码中设置。

## 配置如何生效

- **优先级**　后添加的配置源覆盖先添加的，因此 Orbit 默认覆盖 `appsettings.json`、环境变量和命令行。需要让环境变量优先时，在 `AddConfig` 之后再调用一次 `builder.Configuration.AddEnvironmentVariables()`。
- **读取最新值**　使用 `IOptionsMonitor<T>`，或在每个请求内使用 `IOptionsSnapshot<T>`。`IOptions<T>` 在首次读取后不再变化。
- **格式**　按发布时选择的格式解析，与键名后缀无关。

| 发布格式 | 展开方式 |
| --- | --- |
| `json`、`xml` | 与 .NET 官方配置源一致 |
| `yaml` | 单个文档，根节点为映射，支持锚点和 `<<` 合并键 |
| `properties` | 点号转换为层级，`Db.Host` 读作 `Db:Host`。键中需要保留点号时写作 `\.` |
| `text`、`html` | 整段正文作为一个值，用配置键名读取 |

| 发生的情况 | 必需配置（默认） | `optional: true` |
| --- | --- | --- |
| 启动时不存在 | 终止启动 | 使用其他来源的值，创建后自动生效 |
| 启动时 Orbit 不可用 | 有本地快照时使用快照，否则终止启动 | 有本地快照时使用快照，否则先用其他来源的值，恢复后自动生效 |
| 启动时无权限或正文无法展开 | 终止启动 | 终止启动 |
| 运行中断线 | 保留当前值并重连 | 保留当前值并重连 |
| 运行中发布了无法展开的正文 | 保留当前值，记录错误 | 保留当前值，记录错误 |
| 运行中被删除 | 保留当前值，记录警告。重启后会终止启动 | 移除这些键，回到其他来源的值 |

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
- 省略 `ip` 时使用本机连接 Orbit 的出站地址，适合容器网络和 Kubernetes Pod。经过 NAT 或端口映射时，需要明确指定其他服务能访问的 `ip` 和 `port`。
- 同一进程可多次调用 `AddRegistration`，例如分别公布 HTTP 和 gRPC 端口。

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

[单元测试](../tests/Orbit.UnitTests/Extensions)覆盖格式、快照和故障处理。[进程测试](../tests/hosting.py)启动真实服务端和[示例应用](../examples/OrdersApi)，检查热更新、删除、断线恢复和退出注销。
