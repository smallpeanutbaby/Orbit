<p align="center"><img src="src/Orbit/wwwroot/mark.svg" width="68" alt=""></p>
<h1 align="center">Orbit</h1>
<p align="center"><strong>简体中文</strong> · <a href="README.en.md">English</a></p>
<p align="center"><strong>面向 .NET 应用的服务发现、动态配置与发布管理平台</strong></p>
<p align="center">
  <a href="https://github.com/smallpeanutbaby/Orbit/actions/workflows/verify.yml"><img alt="构建与测试" src="https://github.com/smallpeanutbaby/Orbit/actions/workflows/verify.yml/badge.svg?branch=main"></a>
</p>
<p align="center">
  <a href="#快速启动">快速启动</a> ·
  <a href="#选择-nuget-包">NuGet 包</a> ·
  <a href="#接入-net-应用">接入应用</a> ·
  <a href="#发布一次配置变更">发布配置</a> ·
  <a href="#部署架构">部署</a> ·
  <a href="#常见问题">常见问题</a> ·
  <a href="#文档">全部文档</a>
</p>

Orbit 帮 .NET 团队管理两件事：服务现在有哪些可用的实例，应用现在用的是哪一版配置。服务端是一个 ASP.NET Core 进程，自带网页控制台。应用安装一个 NuGet 包，就能自动注册实例、读取会热更新的配置，并直接用服务名调用其他服务。

它还把应用的负责人、上下游、服务实例、配置和发布记录关联在一起。订单服务出问题时，可以先从应用拓扑找到受影响的上游，再按可用区定位异常实例，最后对照最近一次配置变更。

**服务端 0.0.6**　C# · ASP.NET Core 10 · Dapper · SQLite / PostgreSQL / MySQL / SQL Server

**NuGet 0.0.2**　OrbitHub.Extensions · OrbitHub.Client · OrbitHub.Yarp · OrbitHub.Ocelot，均采用 MIT 许可证

![Orbit 控制台，按服务和可用区显示实例可用数、服务端节点和近期操作](docs/images/overview.png)

<details>
<summary>查看深色主题、应用目录、依赖拓扑和发布审批</summary>

![深色主题](docs/images/dark.png)

![应用目录，支持搜索、排序与团队筛选](docs/images/applications.png)

![应用详情中的直接上下游关系和实例明细](docs/images/topology.png)

![灰度审批中的配置差异和变更比例](docs/images/canary.png)

[紧凑列表](docs/images/application-list.png) · [服务发现](docs/images/services.png) · [配置中心](docs/images/configs.png) · [发布审批](docs/images/releases.png) · [订阅与监听](docs/images/subscriptions.png) · [写入共识](docs/images/consensus.png) · [移动端](docs/images/mobile.png)

</details>

## 可以用它做什么

- **让服务互相找到对方。** 应用开始监听后自动注册，正常退出时注销，异常退出的实例由服务端按租约回收。调用方用服务名发请求，按权重选择健康的实例，连不上时换一个。
- **不重启就更新配置。** Orbit 中的配置合并到 `IConfiguration`，发布新版本后 `IOptionsMonitor` 自动取得新值。支持 JSON、XML、YAML、properties 和纯文本。
- **控制每次变更的影响范围。** 发布前对比差异，可以要求由另一个人审批，先让一部分客户端试用，再全量发布或撤销。历史版本可以回滚，误删的配置可以找回。
- **知道一个应用归谁管、影响谁。** 应用中心记录负责人、团队和上下游，并关联到服务、配置和发布记录。
- **让网关跟着实例走。** YARP 和 Ocelot 的目标地址随实例上下线自动更新，不用改网关配置。
- **按人和资源授权。** 为每个人和每个服务创建独立账号，按命名空间、分组和资源授予读写权限，变更都有审计记录。

## 快速启动

准备 Git 和 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)。默认使用本机 SQLite，不需要安装数据库，也不需要单独构建前端。

### 1. 启动服务端

```bash
git clone https://github.com/smallpeanutbaby/Orbit.git
cd Orbit
dotnet restore Orbit.slnx --locked-mode
dotnet run --project src/Orbit -c Release --no-restore
```

打开 [控制台](http://127.0.0.1:8848)，或检查 [服务就绪状态](http://127.0.0.1:8848/health)，返回 `"status":"UP"` 表示可以使用。用户名是 `admin`，密码在首次启动时自动生成，显示在启动日志里，也保存在 `src/Orbit/data/admin-password`。界面默认是中文，点击登录页或顶栏的 **English** 切换语言。本页截图使用独立的演示数据，首次启动时控制台是空的。

| 首次启动的默认设置 | 默认值 | 修改方式 |
| --- | --- | --- |
| 监听地址 | `http://127.0.0.1:8848`，只接受本机请求 | `ASPNETCORE_URLS`、`Orbit__AllowRemote` |
| 登录 | 控制台和接口都需要。用户名 `admin`，密码自动生成 | `Orbit__AdminToken` |
| 数据库 | SQLite，文件为 `src/Orbit/data/orbit.db` | `Orbit__Provider`、`Orbit__DataDirectory` |
| 命名空间和分组 | `public`、`DEFAULT_GROUP` | 在控制台新建，或由客户端指定 |
| 实例租约 | 15 秒没有心跳标记为不健康，30 秒后移除 | `Orbit__UnhealthyAfterMs`、`Orbit__ExpireAfterMs` |

> 这组默认设置只适合在自己的电脑上试用。给其他人使用前，请先完成[上线前检查](#上线前检查)。

### 2. 注册一个示例服务

保持服务端运行，另开一个终端进入仓库目录，运行托管注册示例。SDK 会注册 `demo-orders` 并自动续约。示例只登记地址 `127.0.0.1:18080`，不会在该端口启动订单服务。应用接入同样需要账号和密码，这里直接使用管理员账号。

```bash
export ORBIT_USERNAME=admin
export ORBIT_PASSWORD="$(cat src/Orbit/data/admin-password)"
dotnet run --project examples/DemoClient -c Release --no-restore -- --managed
```

1. 在控制台顶部选择终端输出的 `demo-…` 命名空间。每次运行都会使用新的命名空间，不会影响其他数据。
2. 进入 **服务发现**，展开 `demo-orders`，开启 **自动刷新** 查看心跳更新。
3. 按 Ctrl+C 结束示例，客户端会尝试注销实例，刷新后实例消失。

想继续用命令行试用注册、发现、发布和监听，请看[快速入门](docs/quickstart.md)。服务注册与应用资料分开管理，要记录负责人、团队和上下游依赖，请在 **应用中心** 创建应用。

## 选择 NuGet 包

所有包都面向 .NET 10。拿不准时选 `OrbitHub.Extensions`。

| 你的项目 | 安装 | 得到什么 | 随包带入的依赖 |
| --- | --- | --- | --- |
| ASP.NET Core 或 Worker 应用 | [OrbitHub.Extensions](docs/hosting.md) | 配置接入 `IConfiguration`，自动注册和注销，`HttpClient` 按服务名调用 | OrbitHub.Client、Microsoft.Extensions 10、YamlDotNet |
| 控制台或桌面程序，或需要自己控制注册和订阅 | [OrbitHub.Client](docs/client.md) | 注册、续约、发现、读写配置、订阅和离线快照的完整 SDK | 无第三方依赖 |
| YARP 网关 | [OrbitHub.Yarp](docs/gateways.md)，建议同时安装 OrbitHub.Extensions | 用 Orbit 中的实例作为集群的目标地址，支持按权重分流 | OrbitHub.Client、YARP 2.3 |
| Ocelot 网关 | [OrbitHub.Ocelot](docs/gateways.md)，建议同时安装 OrbitHub.Extensions | 用 Orbit 中的实例作为路由的下游地址，支持按权重分流 | OrbitHub.Client、Ocelot 25 |

另外三个包都以 `OrbitHub.Client` 为基础并自动带入它，不用重复安装。网关项目同时安装 `OrbitHub.Extensions`，一行 `builder.AddOrbit()` 就能完成连接，路由也可以放进 Orbit 发布。Java、Go、Python 和 Node.js 应用使用[对应的 SDK](docs/sdks.md)。

四个包都发布在 nuget.org，使用同一个版本号，与服务端分开升级。包名以 `OrbitHub` 开头，代码中仍引用 `Orbit`，例如 `using Orbit.Extensions;`。

## 接入 .NET 应用

下面从一个空的 ASP.NET Core 项目开始，把配置、注册和服务间调用都接到 Orbit。请先按[快速启动](#快速启动)运行服务端。

### 1. 创建配置

在控制台的 `public` 空间打开 **配置中心**，新建配置 `orders.json`，格式选 `json`，内容如下。

```json
{ "MaxItems": 20 }
```

这项配置默认必需，不存在时应用不会启动，可以避免应用带着错误的默认值上线。

### 2. 新建项目并安装包

请在 Orbit 仓库以外的目录执行，避免新项目继承仓库的构建设置。已有项目只需要最后一行。

```bash
dotnet new web -n OrdersApi
cd OrdersApi
dotnet add package OrbitHub.Extensions --version 0.0.2
```

### 3. 填写连接信息

将 `appsettings.json` 改为以下内容。`Endpoints` 必填，同一集群有多个节点时都写进数组，客户端会自动切换。`ClusterId` 须与服务端一致，用来防止连错环境。`AppId` 是应用中心里的应用编码，方便在订阅目录中找到这个应用。

```json
{
  "OrbitClient": {
    "Endpoints": [ "http://127.0.0.1:8848" ],
    "ClusterId": "default",
    "AppId": "orders-api"
  }
}
```

再为应用创建账号。在控制台打开 **账号与授权 → 新建账号**，用户名填 `orders-api`，类型选 **服务账号**，添加两条规则：读取配置 `orders.json`，读写服务 `orders`。保存后会显示一次密码，通过环境变量交给应用，不要写进 `appsettings.json`。

```bash
export OrbitClient__Username=orders-api
export OrbitClient__Password='<password>'
```

PowerShell 使用 `$env:OrbitClient__Username = 'orders-api'` 的写法。

### 4. 修改 Program.cs

```csharp
using Microsoft.Extensions.Options;
using Orbit.Extensions;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://*:8080");
builder.AddOrbit()
    .AddConfig("orders.json", section: "Orders")
    .AddRegistration("orders", port: 8080);
builder.Services.Configure<OrderSettings>(builder.Configuration.GetSection("Orders"));

var app = builder.Build();
app.MapGet("/settings", (IOptionsMonitor<OrderSettings> settings) => settings.CurrentValue);
await app.RunAsync();

public sealed class OrderSettings
{
    public int MaxItems { get; set; } = 10;
}
```

| 调用 | 作用 |
| --- | --- |
| `AddOrbit()` | 读取 `OrbitClient` 配置节并建立连接，每个应用调用一次。之后可以注入 `OrbitClient` 直接使用 SDK |
| `AddConfig("orders.json", section: "Orders")` | 把 `orders.json` 的内容放到 `Orders` 配置节，并持续接收新版本 |
| `AddRegistration("orders", port: 8080)` | 应用开始监听后注册为服务 `orders`，退出时注销 |

### 5. 运行并修改配置

```bash
dotnet run
```

1. 打开 [/settings](http://127.0.0.1:8080/settings)，看到 `{"maxItems":20}`。
2. 打开控制台的 **服务发现**，`orders` 下出现了刚启动的实例。
3. 在 **配置中心** 把 `MaxItems` 改成 `30` 并提交。刷新 `/settings`，看到的就是新值，应用没有重启。
4. 按 Ctrl+C 停止应用，实例随即从服务列表中消失。

### 6. 按服务名调用其他服务

在 `builder.Build()` 之前为 `HttpClient` 加上服务发现：

```csharp
builder.Services.AddHttpClient("inventory").AddOrbitDiscovery("inventory");
```

之后的请求会自动发到 `inventory` 的某个可用实例，调用代码里不需要出现 IP 和端口。应用的账号需要有服务 `inventory` 的读取权限。

```csharp
app.MapGet("/stock", (IHttpClientFactory clients, CancellationToken ct) =>
    clients.CreateClient("inventory").GetStringAsync("/stock", ct));
```

每次请求按控制台中的权重选择实例。连接无法建立时换一个重试，最多尝试三个。没有可用实例时抛出 `HttpRequestException`。

### 出现故障时应用会怎样

| 情况 | 应用的表现 |
| --- | --- |
| Orbit 使用的数据库中断 | 可以继续读取配置、注册和发现服务，应用重启也不受影响，默认最长 30 分钟。发布配置等操作须等数据库恢复，见[数据库中断时继续工作](docs/operations.md#数据库中断时继续工作) |
| 运行中与 Orbit 断线 | 配置保留当前值，服务间调用沿用最后收到的地址，后台自动重连 |
| 启动时 Orbit 不可用 | 必需配置读不到会终止启动。设置 `optional: true` 后先用其他来源的值，恢复后自动生效。也可以启用[加密快照](docs/hosting.md#断网时仍能启动) |
| 发布了应用无法读取的内容，例如根节点是数组的 JSON，或把数字写成了文字 | 保留当前值，并记录错误日志。有语法错误的内容在发布时就会被服务端拒绝 |
| 运行中删除了必需配置 | 保留当前值，并记录警告。重启后会终止启动 |
| 某个实例连不上 | 换一个实例重试，10 秒内优先避开它 |
| 应用崩溃，没有来得及注销 | 实例在租约到期后移除，默认 30 秒。[开启断线移除](docs/discovery.md#进程崩溃后立即移除)后只要几秒 |

配置格式、优先级、多实例注册和类型化客户端见[宿主接入指南](docs/hosting.md)。

### 接入 YARP 网关

在网关项目中安装 `OrbitHub.Yarp` 和 `OrbitHub.Extensions`，同样在 `appsettings.json` 中填写 `OrbitClient`。路由仍由网关定义，目标地址交给 Orbit。

```csharp
using Orbit.Client.Services;
using Orbit.Extensions;
using Orbit.Yarp;

var builder = WebApplication.CreateBuilder(args);
builder.AddOrbit();
builder.Services.AddReverseProxy()
    .LoadFromConfig(builder.Configuration.GetSection("ReverseProxy"))
    .AddOrbitCluster("orders", new OrbitServiceTarget("orders"));

var app = builder.Build();
app.MapReverseProxy();
await app.RunAsync();
```

`AddOrbitCluster` 的第一个参数是路由引用的 YARP 集群标识，`OrbitServiceTarget` 指定 Orbit 中的服务名。完整的路由配置、按权重分流和 Ocelot 的写法见[网关接入指南](docs/gateways.md)。

### 接入其他语言的应用

Java、Go、Python 和 Node.js 有[功能相同的 SDK](docs/sdks.md)，可以注册实例、发现服务、读取和监听配置。没有 SDK 的语言直接调用 HTTP 接口，例如查询 `orders` 的可用实例：

```bash
curl -fsS -u "$ORBIT_USERNAME:$ORBIT_PASSWORD" \
  "http://127.0.0.1:8848/api/v1/services/instances?service=orders&availableOnly=true"
```

注册、心跳、配置和订阅的请求示例见 [HTTP API](docs/api.md)，完整定义见 [OpenAPI](docs/openapi.yaml)。

## 发布一次配置变更

每次修改都会带上当前的修订号。如果别人已经先改过，提交会被拒绝，不会覆盖对方的内容。

1. **提交。** 在 **配置中心** 编辑并核对差异。单人开发可以直接发布，立即生效。
2. **审批。** 服务端设置 `Orbit__RequireApproval=true` 后，修改须先提交申请，由另一位管理员核对差异后批准。
3. **灰度。** 申请可以指定比例，例如 20%。命中的客户端读到新值，其余客户端继续读原来的值。是否命中由客户端标识决定，应用要参与灰度，须设置 `OrbitClient:ClientId`。也可以[指定 IP 网段或标签](docs/releases.md#指定-ip-或标签)，让某几台机器先用。
4. **全量或撤销。** 没有问题就全量发布。有问题就撤销，命中的客户端会回到原来的版本。

已经全量发布的配置可以从历史中选择旧版本重新发布。删除的配置可以在 **配置回收站** 找回，每个键保留最近 30 次变更。操作步骤和状态规则见[配置发布与恢复](docs/releases.md)。

## 能力与边界

| 模块 | 可用能力 | 需要注意 |
| --- | --- | --- |
| [应用中心](docs/applications.md) | 负责人、团队、版本、上下游、关联服务与配置 | 拓扑只展示已声明的直接依赖，不统计实际调用 |
| [服务发现](docs/api.md) | 临时租约、持久实例、主动探活、权重与可用区筛选、[保护阈值](docs/api.md#保护阈值)、批量管理 | 可以[按模式订阅](docs/streams.md#按模式订阅一批服务或配置)一批服务，分组不能使用模式 |
| [配置发布](docs/releases.md) | 修订号并发控制、差异对比、审批、按比例或按 IP、标签灰度、回滚与恢复 | 每个键最多同时灰度 10 个版本 |
| [订阅与监听](docs/streams.md) | 服务和配置 SSE、配置长轮询、重连、活跃订阅目录 | 重连恢复当前状态，事件流不保证逐条回放 |
| [配置迁移](docs/capacity.md) | 跨空间克隆、配额、批量导入与导出 | 大文件可拆分，每份独立提交 |
| [访问控制](docs/identity.md) | 个人及服务账号、可复用的角色、凭据轮换、按资源授权和审计 | 没有对接 LDAP 或单点登录 |

Orbit 使用独立的 [HTTP API](docs/api.md) 、[C# SDK](docs/client.md) 和[其他语言的 SDK](docs/sdks.md)，不兼容 Nacos 等产品的客户端。评估迁移前请先看[选型前先确认](docs/comparison.md#选型前先确认)和[与 Nacos 开源版的逐项对照](docs/comparison.md)。单节点压测覆盖到 10000 个实例，数据和已知限制见[性能记录](docs/performance.md#千级实例压测)。

## 部署架构

```mermaid
flowchart TB
  Apps["业务应用 · C# SDK / HTTP"] --> A["Orbit 节点 A"]
  Apps --> B["Orbit 节点 B"]
  Console["浏览器控制台"] --> A
  A --> SQL[("主库 · Dapper")]
  B --> SQL
  A -. "可选写入确认" .-> Quorum["独立 etcd 投票组"]
  B -.-> Quorum
  A -. "定期导出加密快照" .-> Standby[("异地备库")]
```

| 部署方式 | 适合 | 需要准备 |
| --- | --- | --- |
| **单机** | 试用、开发环境，或只有一台服务器 | 使用 [SQLite](docs/sqlite.md)，保留好数据目录即可 |
| **多节点** | 需要在一个节点停机时继续服务 | [PostgreSQL](docs/postgresql.md)、[MySQL](docs/mysql.md) 或 [SQL Server](docs/sqlserver.md)。节点共享数据库和集群 ID，节点 ID 必须唯一 |
| **异地备库** | 主库所在机房不可用时需要恢复 | 一个独立的空数据库。备库通过异步快照更新，提升前需要隔离旧主并[核对复制进度](docs/recovery.md) |
| **写入确认** | 需要由第三方确认哪个主库可以写入 | 至少三个成员的 etcd，见[写入共识](docs/consensus.md) |

节点之间不直接通信，都通过共享数据库协作，所以生产环境还要配置[数据库主备自动切换](docs/operations.md#数据库主备自动切换)。同一个数据库可以承载多个集群，用不同的集群 ID 隔离数据。想在本机体验多节点，可以用 Docker Compose 运行[双集群三节点示例](deploy/README.md)。

Docker、systemd 和 Kubernetes 的安装步骤见[部署](docs/deployment.md)，四种数据库的差别见[选择数据库](docs/databases.md)。

### 上线前检查

1. **分开使用账号。** 为每个人和每个应用创建[独立账号](docs/identity.md)，不要共用管理员密码。多节点部署时设置 `Orbit__AdminToken`，各节点使用相同的值。
2. **使用 HTTPS。** 由反向代理提供 HTTPS 时，还要[登记代理地址](docs/operations.md#通过-https-反向代理访问)，否则无法登录控制台。
3. **加密敏感配置。** 配置正文默认以明文保存，设置 `Orbit__ConfigKeys` 后[加密存储](docs/releases.md)。密钥需要单独备份，丢失后无法读取已加密的内容。
4. **限制连接池。** 多节点部署时，让所有节点的连接数合计低于数据库上限，见[设置数据库连接池](docs/operations.md#设置数据库连接池)。
5. **安排备份。** 按[备份与切主](docs/recovery.md)设置快照，并实际演练一次恢复。
6. **接入监控。** 采集 `/metrics`，按[运行手册](docs/operations.md)配置告警。

全部参数及默认值见[服务端参数](docs/settings.md)。

## 常见问题

<details>
<summary>找不到 OrbitHub.Extensions 这个包</summary>

包从 nuget.org 下载。运行 `dotnet nuget list source`，确认 `https://api.nuget.org/v3/index.json` 已经启用。使用公司内部源或镜像时，确认它已经同步这个包。

</details>

<details>
<summary>应用启动失败，提示配置不存在</summary>

`AddConfig` 默认要求配置存在。请核对配置键、命名空间和分组，默认是 `public` 和 `DEFAULT_GROUP`。还要确认应用的账号有这项配置的读取权限。允许配置暂时不存在时，传入 `optional: true`。

</details>

<details>
<summary>配置已经发布，应用里还是旧值</summary>

- 用 `IOptionsMonitor<T>` 或 `IOptionsSnapshot<T>` 读取。`IOptions<T>` 首次读取后不再变化。
- 确认发布的是全量版本。灰度期间，没有设置 `ClientId` 和 `Labels` 的应用始终读到原来的值。
- 查看应用日志。内容无法读取或类型不对时，例如把数字写成了文字，应用会保留当前值并记录错误。

</details>

<details>
<summary>配置和环境变量同时设置了一个值，以哪个为准</summary>

后添加的配置源优先，所以 Orbit 默认覆盖 `appsettings.json`、环境变量和命令行。需要让环境变量优先时，在 `AddConfig` 之后再调用一次 `builder.Configuration.AddEnvironmentVariables()`。

</details>

<details>
<summary>服务已经注册，其他机器却连不上</summary>

没有指定 `ip` 时，注册的是本机连接 Orbit 时使用的地址。如果 `Endpoints` 写的是 `127.0.0.1`，注册的也是 `127.0.0.1`，只有本机能访问。请把 `Endpoints` 改为其他机器也能访问的地址。经过 NAT 或端口映射时，在 `AddRegistration` 中明确指定 `ip` 和 `port`。应用自身也要监听对外的网卡，而不只是 `localhost`。

</details>

<details>
<summary>应用崩溃后立即重启，过了一会儿才出现在服务列表</summary>

上次的租约还没有到期。SDK 会等它过期后再注册，默认最多约 30 秒，避免覆盖仍在运行的进程。正常退出会主动注销，没有这段等待。[开启断线移除](docs/discovery.md#进程崩溃后立即移除)后，崩溃的实例几秒内移除，重启时也不用等。

</details>

<details>
<summary>怎样区分开发、测试和生产环境</summary>

推荐每个环境使用独立的服务端和数据库。共用一套服务端时，用命名空间区分，在应用中设置 `OrbitClient:NamespaceId`，并按命名空间授权。用不同的集群 ID 可以在同一个数据库中隔离数据，但仍共享数据库的故障范围。

</details>

<details>
<summary>通过 HTTPS 域名打开控制台，登录返回 403</summary>

Orbit 需要知道哪个反向代理可信。设置 `Orbit__TrustedProxies` 为代理的 IP，并让代理传递 `Host`、`X-Forwarded-Proto` 和 `X-Forwarded-For`。nginx 配置示例见[通过 HTTPS 反向代理访问](docs/operations.md#通过-https-反向代理访问)。

</details>

更多排查步骤见[故障排查](docs/troubleshooting.md)，接口返回的错误码见[错误码](docs/errors.md)。

## 文档

**接入应用**

| 文档 | 内容 |
| --- | --- |
| [快速入门](docs/quickstart.md) | 用命令行完成注册、发现、发布和监听 |
| [核心概念](docs/concepts.md) | 集群、命名空间、实例、租约、修订号和灰度 |
| [服务发现](docs/discovery.md) | 实例从注册到移除的过程，发布和故障时怎样控制流量 |
| [宿主接入](docs/hosting.md) | OrbitHub.Extensions：配置源、自动注册、按服务名调用 |
| [C# 客户端](docs/client.md) | OrbitHub.Client：租约、订阅、配置读写、离线快照 |
| [网关接入](docs/gateways.md) | OrbitHub.Yarp 和 OrbitHub.Ocelot：路由、权重、本地验证 |
| [其他语言的 SDK](docs/sdks.md) | Java、Go、Python 和 Node.js 的安装、示例和行为说明 |
| [通过 DNS 查询](docs/dns.md) | 没有 SDK 的程序、Nginx 和 Kubernetes 用域名找到服务 |
| [本地应急文件](docs/override.md) | Orbit 不可用时，手动让应用改用指定的地址和配置 |
| [HTTP API](docs/api.md) · [OpenAPI](docs/openapi.yaml) · [错误码](docs/errors.md) | 接口定义、请求示例和错误处理 |
| [实时订阅](docs/streams.md) | SSE 事件、增量推送、长轮询和订阅目录 |

**使用控制台**

| 文档 | 内容 |
| --- | --- |
| [控制台手册](docs/console.md) | 每个页面的用途和操作步骤 |
| [应用中心](docs/applications.md) | 登记应用、负责人和上下游 |
| [配置发布与恢复](docs/releases.md) | 审批、灰度、回滚、加密和找回 |
| [配置克隆与容量](docs/capacity.md) | 跨空间克隆、配额、导入导出 |
| [账号与授权](docs/identity.md) | 个人和服务账号、凭据轮换、授权规则 |

**部署和运维**

| 文档 | 内容 |
| --- | --- |
| [服务端参数](docs/settings.md) | 全部参数、默认值和取值规则 |
| [部署](docs/deployment.md) · [Docker Compose 示例](deploy/README.md) | Docker 单机、systemd、Compose 多节点和 Kubernetes |
| [选择数据库](docs/databases.md) | 对比 [SQLite](docs/sqlite.md)、[PostgreSQL](docs/postgresql.md)、[MySQL](docs/mysql.md) 和 [SQL Server](docs/sqlserver.md)，以及怎样更换 |
| [运行手册](docs/operations.md) | 上线步骤、反向代理、监控告警和节点管理 |
| [故障排查](docs/troubleshooting.md) | 启动、登录、服务发现、配置和性能问题 |
| [备份与切主](docs/recovery.md) · [写入共识](docs/consensus.md) | 异地备库、恢复演练和写入身份确认 |
| [升级说明](docs/upgrade.md) | 升级顺序、备份和回退 |

**评估和参与开发**

| 文档 | 内容 |
| --- | --- |
| [功能对照](docs/comparison.md) · [性能记录](docs/performance.md) | 与 Nacos 的差距、实测容量和已知限制 |
| [架构与代码导航](docs/architecture.md) · [工程复查](docs/review.md) | 调用链、事务和锁、数据表、已知问题 |
| [测试矩阵](docs/testing.md) · [贡献指南](CONTRIBUTING.md) | 测试命令、代码约定和发布流程 |

## 开发与验证

| 项目 | 职责 |
| --- | --- |
| `src/Orbit.Domain` | 领域规则，不依赖数据库和 HTTP |
| `src/Orbit.Application` | 编排用例，定义需要的存储接口 |
| `src/Orbit.Infrastructure` | 用 Dapper 实现存储、集群协作和恢复 |
| `src/Orbit` | HTTP 接口、认证和控制台 |
| `src/Orbit.Client`、`src/Orbit.Extensions`、`src/Orbit.Yarp`、`src/Orbit.Ocelot` | 发布到 NuGet 的四个包 |
| `sdk` | Java、Go、Python 和 Node.js SDK，与服务端使用同一套验收测试 |
| `examples` | 四个包各自的可运行示例 |

提交前运行全部测试，需要 Python 3.10+、Node.js 22+ 和 .NET 10 SDK。修改 `sdk` 目录时，另外运行[各语言的验收测试](docs/testing.md#其他语言的-sdk)。

```bash
python3 tests/verify.py
node --test tests/*.test.cjs
```

跨库迁移、Windows LocalDB 和三节点故障演练见[测试矩阵](docs/testing.md)。修改代码前请先阅读[贡献指南](CONTRIBUTING.md)。

## 许可证

本项目采用 [MIT 许可证](LICENSE)。
