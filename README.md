<p align="center"><img src="src/Orbit/wwwroot/mark.svg" width="60" alt=""></p>
<h1 align="center">Orbit</h1>
<p align="center">基于 .NET 10 的服务注册发现与动态配置中心</p>
<p align="center">
  <a href="https://github.com/smallpeanutbaby/Orbit/actions/workflows/verify.yml"><img alt="构建与测试" src="https://github.com/smallpeanutbaby/Orbit/actions/workflows/verify.yml/badge.svg?branch=main"></a>
</p>
<p align="center">
  <a href="docs/quickstart.md">快速入门</a> ·
  <a href="docs/console.md">控制台</a> ·
  <a href="docs/client.md">C# SDK</a> ·
  <a href="docs/api.md">HTTP API</a> ·
  <a href="docs/architecture.md">架构设计</a>
</p>

![Orbit 运行概览，展示实例健康状态、可用区分布和近期变更](docs/images/overview.png)

<details>
<summary>更多界面 · 应用中心、依赖拓扑、配置发布</summary>

![应用中心](docs/images/applications.png)
![应用依赖拓扑](docs/images/topology.png)
![灰度发布](docs/images/canary.png)

[服务发现](docs/images/services.png) · [配置中心](docs/images/configs.png) · [订阅与监听](docs/images/subscriptions.png) · [移动端](docs/images/mobile.png)

</details>

## 核心能力

| 模块 | 功能 |
| --- | --- |
| [应用中心](docs/applications.md) | 团队与负责人、服务和配置关联、声明式依赖拓扑 |
| [服务发现](docs/streams.md) | 实例注册、健康检查、可用区筛选、SSE 订阅 |
| [配置管理](docs/releases.md) | 版本对比、审批、灰度发布、回滚、[跨空间克隆与配额](docs/capacity.md) |
| [平台管理](docs/operations.md) | 多集群与命名空间隔离、[资源授权](docs/identity.md)、操作审计 |

数据访问基于 Dapper，支持 SQLite、PostgreSQL、MySQL 和 [SQL Server](docs/sqlserver.md)。

## 本地启动

安装 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) 后执行以下命令。

```bash
git clone https://github.com/smallpeanutbaby/Orbit.git
cd Orbit
dotnet restore Orbit.slnx --locked-mode
dotnet run --project src/Orbit -c Release --no-restore
```

打开 [127.0.0.1:8848](http://127.0.0.1:8848)。默认使用 SQLite，本机请求具有管理权限。共享部署前请先[启用认证](docs/identity.md)。

## 部署与开发

**v0.5.0** · [升级指南](docs/upgrade.md) · [配置参考](docs/settings.md) · [写入共识](docs/consensus.md) · [容灾恢复](docs/recovery.md) · [测试](docs/testing.md) · [已知限制](docs/review.md) · [贡献指南](CONTRIBUTING.md)
