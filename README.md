<p align="center"><img src="src/Orbit/wwwroot/mark.svg" width="68" alt=""></p>
<h1 align="center">Orbit</h1>
<p align="center"><strong>简体中文</strong> · <a href="README.en.md">English</a></p>
<p align="center"><strong>面向 .NET 应用的服务发现、动态配置与发布管理平台</strong></p>
<p align="center">
  <a href="https://github.com/smallpeanutbaby/Orbit/actions/workflows/verify.yml"><img alt="构建与测试" src="https://github.com/smallpeanutbaby/Orbit/actions/workflows/verify.yml/badge.svg?branch=main"></a>
</p>
<p align="center">
  <a href="#快速启动">快速启动</a> ·
  <a href="#接入-net-应用">接入应用</a> ·
  <a href="docs/console.md">控制台</a> ·
  <a href="docs/client.md">C# SDK</a> ·
  <a href="docs/gateways.md">网关接入</a> ·
  <a href="docs/openapi.yaml">OpenAPI</a> ·
  <a href="docs/architecture.md">架构设计</a> ·
  <a href="docs/comparison.md">功能对照</a>
</p>

Orbit 把一个应用的负责人、服务实例、配置和发布记录放在一起。排查订单服务时，可以从应用拓扑找到上游调用方，按可用区定位异常实例，再对照最近一次配置变更。

**0.0.1**　C# · ASP.NET Core 10 · Dapper · SQLite / PostgreSQL / MySQL / SQL Server

**NuGet 0.0.1**　应用用 [Orbit.Extensions](docs/hosting.md) 接入 `IConfiguration`、自动注册和按服务名调用，只需 SDK 时用 [Orbit.Client](docs/client.md)，网关按需选择 [Orbit.Yarp 或 Orbit.Ocelot](docs/gateways.md)。四个包均采用 MIT 许可证。

![Orbit 控制台，按服务和可用区显示实例可用数、服务端节点和近期操作](docs/images/overview.png)

<details>
<summary>查看深色主题、应用目录、依赖拓扑和发布审批</summary>

![深色主题](docs/images/dark.png)

![应用目录，支持搜索、排序与团队筛选](docs/images/applications.png)

![应用详情中的直接上下游关系和实例明细](docs/images/topology.png)

![灰度审批中的配置差异和变更比例](docs/images/canary.png)

[紧凑列表](docs/images/application-list.png) · [服务发现](docs/images/services.png) · [配置中心](docs/images/configs.png) · [发布审批](docs/images/releases.png) · [订阅与监听](docs/images/subscriptions.png) · [写入共识](docs/images/consensus.png) · [移动端](docs/images/mobile.png)

</details>

## 快速启动

准备 Git 和 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)。服务进程直接提供控制台，无需单独安装前端依赖。

```bash
git clone https://github.com/smallpeanutbaby/Orbit.git
cd Orbit
dotnet restore Orbit.slnx --locked-mode
dotnet run --project src/Orbit -c Release --no-restore
```

打开 [控制台](http://127.0.0.1:8848) 或检查 [服务就绪状态](http://127.0.0.1:8848/health)。默认使用本机 SQLite，初始空间为 `public`。截图使用独立的演示数据。点击登录页或顶栏的 **English** 切换语言，点击 **简体中文** 切回。

在第二个终端进入仓库目录，运行托管注册示例。SDK 会注册 `demo-orders` 并自动续约。示例只登记地址 `127.0.0.1:18080`，不会在该端口启动订单服务。

```bash
dotnet run --project examples/DemoClient -c Release --no-restore -- --managed
```

1. 在控制台顶部选择终端输出的 `demo-…` 命名空间。
2. 进入 **服务发现**，展开 `demo-orders`，开启 **自动刷新** 查看心跳更新。
3. 按 Ctrl+C 结束示例，客户端会尝试注销实例。

服务注册与应用资料分开管理。要记录负责人、团队和上下游依赖，请在 **应用中心** 创建应用。

> 默认本机请求具有管理权限。共享部署前请先[启用认证](docs/identity.md)、配置 TLS，并按需启用[配置正文加密](docs/releases.md)。由反向代理提供 HTTPS 时，还要[登记代理地址](docs/operations.md#通过-https-反向代理访问)，否则无法登录控制台。

## 接入 .NET 应用

以 ASP.NET Core 应用为例，把配置和注册都交给 Orbit。

1. 在控制台的 `public` 空间新建配置 `orders.json`，格式选 `json`，内容填 `{ "MaxItems": 20 }`。这项配置默认必需，不存在时应用不会启动。
2. 在自己的 .NET 10 Web 项目中安装包。0.0.1 发布到 nuget.org 之前，先按[本地包说明](docs/client.md#使用本地包)添加包源。

```bash
dotnet add package Orbit.Extensions --version 0.0.1
```

3. 在 `appsettings.json` 中加入连接信息。服务端启用认证后，用环境变量 `OrbitClient__Token` 提供令牌。

```json
{
  "OrbitClient": {
    "Endpoints": [ "http://127.0.0.1:8848" ],
    "ClusterId": "default",
    "AppId": "orders-api"
  }
}
```

4. 将 `Program.cs` 改为以下内容并运行。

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

打开 [/settings](http://127.0.0.1:8080/settings) 会看到 `{"maxItems":20}`，**服务发现** 中出现 `orders`。在控制台修改 `MaxItems` 并提交，刷新页面即可看到新值，无需重启应用。

按服务名调用、断网启动和多实例注册见[宿主接入指南](docs/hosting.md)。

## 能力与边界

| 模块 | 可用能力 | 需要注意 |
| --- | --- | --- |
| [应用中心](docs/applications.md) | 负责人、团队、版本、上下游、关联服务与配置 | 拓扑展示已声明的直接依赖 |
| [服务发现](docs/api.md) | 临时租约、持久实例、主动探活、权重与可用区筛选 | 服务从实例汇总，SDK 和网关可按权重选择实例 |
| [配置发布](docs/releases.md) | 修订号并发控制、差异对比、审批、灰度、回滚与恢复 | 灰度按客户端标识分桶，每个键同时生效一个候选 |
| [订阅与监听](docs/streams.md) | 服务和配置 SSE、配置长轮询、重连、活跃订阅目录 | 重连恢复当前状态，事件流不保证逐条回放 |
| [配置迁移](docs/capacity.md) | 跨空间克隆、配额、批量导入与导出 | 大文件可拆分，每份独立提交 |
| [访问控制](docs/identity.md) | 个人及服务账号、凭据轮换、按资源授权和审计 | 授权直接关联账号 |

Orbit 使用独立的 [HTTP API](docs/api.md) 和 [C# SDK](docs/client.md)。评估迁移前可查阅[与 Nacos 开源版的逐项对照](docs/comparison.md)。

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

- **单机**使用 SQLite 即可。多主机部署选择 PostgreSQL、MySQL 或 [SQL Server](docs/sqlserver.md)。
- **多节点**共享业务库和集群 ID，节点 ID 必须唯一。不同集群 ID 隔离业务数据。可直接运行[双集群三节点示例](deploy/README.md)。
- **故障恢复**可选 [etcd 写入确认](docs/consensus.md)。备库通过异步快照更新，提升前需要隔离旧主并[核对复制进度](docs/recovery.md)。

## 开发与验证

`Orbit.Domain` 定义领域规则，`Orbit.Application` 编排用例，`Orbit.Infrastructure` 实现存储与集群协作，`Orbit` 托管 HTTP 接口和控制台。`Orbit.Client` 可独立引用。

```bash
python3 tests/verify.py
node --test tests/*.test.cjs
```

测试需要 Python 3.10+、Node.js 22+ 和 .NET 10 SDK。跨库迁移、Windows LocalDB 和三节点故障演练见[测试矩阵](docs/testing.md)。

| 接入 | 运维 | 维护 |
| --- | --- | --- |
| [注册与发布示例](docs/quickstart.md) | [参数参考](docs/settings.md) | [源码与调用链](docs/architecture.md) |
| [IConfiguration 与依赖注入](docs/hosting.md) · [C# 客户端](docs/client.md) | [监控与告警](docs/operations.md) | [升级清单](docs/upgrade.md) |
| [API 请求示例](docs/api.md) · [错误码](docs/errors.md) | [性能记录](docs/performance.md) | [复查记录](docs/review.md) · [贡献指南](CONTRIBUTING.md) |

## 许可证

本项目采用 [MIT 许可证](LICENSE)。
