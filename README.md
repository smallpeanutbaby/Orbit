# Orbit

**C# 服务注册、发现与配置中心** · 0.2.0 · .NET 10 · Dapper · PostgreSQL / MySQL / SQLite

Orbit 将服务注册、配置管理和中文控制台放在同一个 ASP.NET Core 进程中。多节点通过共享关系数据库协作。客户端支持在同一集群的多个地址间切换。

[架构与数据模型](docs/architecture.md) · [HTTP 接口](docs/api.md) · [双集群部署](deploy/README.md) · [测试说明](docs/testing.md)

## 先在本机启动

安装 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)，从仓库根目录运行以下命令。

```sh
dotnet restore Orbit.slnx --locked-mode
dotnet run --project src/Orbit
```

打开 [http://127.0.0.1:8848](http://127.0.0.1:8848)。默认使用本机 SQLite，空库自动建表，初始界面没有演示数据。默认仅接受本机请求，未配置认证，本机进程均可读写。若使用单独的运行包，只需 ASP.NET Core Runtime 10，在解压目录中运行 `dotnet Orbit.dll`。

保持服务端运行，另开终端执行以下命令。

```sh
dotnet run --project examples/DemoClient -- --watch
```

客户端会打印独立的 `demo-...` 命名空间。刷新网页，在顶部切换到该命名空间，查看示例服务与配置。示例只注册地址，不在 18080 上提供业务网站。按 Ctrl+C 时客户端会注销实例并删除演示配置。去掉 `--watch` 可只执行一次。

## 使用控制台

| 页面 | 操作 |
| --- | --- |
| 运行概览 | 查看健康率、可用数量、服务集群分布、节点和最近操作 |
| 服务发现 | 注册、编辑、禁用和注销实例，按服务名、分组、健康状态或机房筛选 |
| 配置中心 | 发布配置，比较版本的逐行差异，将历史内容恢复为新版本 |
| 集群节点 | 查看节点地址、版本、最近心跳和在线状态，管理员可切换服务端集群 |
| 命名空间 | 创建环境、编辑描述、切换工作范围，删除空命名空间 |
| 操作审计 | 查看当前命名空间最近的配置、实例和命名空间变更 |

## 数据库选择

| Provider | 连接方式 | 适用环境 |
| --- | --- | --- |
| `SQLite` | `Orbit__DataDirectory` 下的 `orbit.db` | 本机单节点开发。同机多进程共享文件仅用于测试 |
| `PostgreSQL`、`pgsql` | Npgsql 连接字符串 | 多节点共享一个 PostgreSQL 主库 |
| `MySQL` | MySqlConnector 连接字符串，使用 InnoDB 和 utf8mb4 | 多节点共享一个 MySQL 主库 |

服务端每次启动选择一种存储。外部数据库需事先创建空库并授予应用建表、索引和读写权限。更换 Provider 不会跨库搬运已有数据。

例如，使用 Bash 启动一个连接 PostgreSQL 的节点。将 `ORBIT_PG_DSN` 设为实际连接字符串，使用部署平台的秘密配置提供 `ORBIT_ADMIN_TOKEN`。

```sh
export Orbit__Provider=PostgreSQL
export Orbit__ConnectionString="${ORBIT_PG_DSN:?Set ORBIT_PG_DSN}"
export Orbit__AdminToken="${ORBIT_ADMIN_TOKEN:?Set ORBIT_ADMIN_TOKEN}"
export Orbit__ClusterId=alpha
export Orbit__NodeId=alpha-1
dotnet run --project src/Orbit -- --urls http://127.0.0.1:8848
```

同一数据库和集群使用相同租约设置，每个节点使用唯一的 NodeId。第二个节点改为 `alpha-2`，本机测试时端口改为 8849。使用不同的 ClusterId 可以在同一数据库内创建独立的数据范围。需要现成配置请参阅 [PostgreSQL 双集群三节点 Compose 示例](deploy/README.md)，其中也包含 MySQL 连接示例。

## 运行参数

配置来自 `src/Orbit/appsettings.json`、环境变量和命令行。环境变量中的双下划线对应配置层级。数据库连接字符串、令牌和认证密钥不要提交到仓库。

| 环境变量 | 默认值 | 作用 |
| --- | --- | --- |
| `ASPNETCORE_URLS` | `http://127.0.0.1:8848` | HTTP(S) 监听地址 |
| `Orbit__AllowRemote` | false | 放开本机访问限制，需同时启用认证 |
| `Orbit__Provider` | SQLite | 数据库驱动 |
| `Orbit__DataDirectory` | data | SQLite 数据路径，相对应用内容根目录 |
| `Orbit__ConnectionString` | 空 | 外部数据库连接字符串 |
| `Orbit__Mode` | SQLite 为 Standalone，外部库为 Cluster | 本机独占文件或多进程共享 |
| `Orbit__ClusterId` / `Orbit__NodeId` | default / 主机名与端口 | 服务端集群和节点标识 |
| `Orbit__AdvertisedAddress` | 第一个监听地址 | 展示给管理员的地址 |
| `Orbit__UnhealthyAfterMs` / `Orbit__ExpireAfterMs` | 15000 / 30000 | 临时服务实例不健康和移除阈值 |
| `Orbit__NodeHeartbeatMs` / `Orbit__NodeTimeoutMs` | 2000 / 10000 | 服务端节点续约间隔和失联阈值 |
| `Orbit__AdminToken` | 空 | 开启认证，控制台账号为 admin |
| `Orbit__WriterToken` / `Orbit__ReaderToken` | 空 | 可选 writer、reader 账号 |
| `Orbit__KeyDirectory` | 空 | ASP.NET Core Cookie 保护密钥目录，未设置时仅在当前进程有效 |

认证开启后，角色对应的独立随机令牌即登录口令，长度为 24–512 个非空白 ASCII 字符。API 使用 Bearer。示例客户端通过 `ORBIT_TOKEN` 读取令牌，`ORBIT_URL` 可设置为同一集群的多个根地址，以逗号分隔。跨节点复用登录状态需要同一集群的节点共用受保护的密钥目录，并使用一致的角色配置。不要在公网传输明文 HTTP 令牌。

## 升级、测试与发布

从 0.1 升级 SQLite 前，停掉旧服务并备份整个数据目录。在新版本指定原来的 `Orbit__DataDirectory`。首次启动会事务性导入旧表的持久实例和配置历史，保留原表。迁移后新增的记录仅写入新表，回退旧程序前要恢复备份。不要让新旧进程同时使用同一数据目录。

```sh
dotnet test tests/Orbit.UnitTests -c Release
python3 tests/verify.py
dotnet publish src/Orbit/Orbit.csproj -c Release --no-self-contained -p:UseAppHost=false -o artifacts/Orbit
```

## 适用边界

Orbit 独立实现了 [Nacos v1 HTTP API](https://nacos.io/en/docs/v1/open-api/) 的一部分。当前版本没有实现官方 2.x/3.x SDK 所需的完整 gRPC 通道、Raft、Distro 或跨库复制。服务端可多节点运行，可用性仍依赖共享数据库。配置内容与历史在库中以明文保存。账号按角色共享，命名空间和集群提供逻辑隔离，同库集群应处于同一管理信任范围。上线前需另行落实 TLS、密钥管理、数据库备份与高可用、容量评估和故障演练。
