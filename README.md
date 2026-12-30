<p align="center"><img src="src/Orbit/wwwroot/mark.svg" width="64" alt="Orbit"></p>
<h1 align="center">Orbit</h1>
<p align="center"><strong>用 C# 构建的服务发现与动态配置中心</strong></p>
<p align="center">0.5.0 · .NET 10 · ASP.NET Core · Dapper · SQLite / PostgreSQL / MySQL / SQL Server</p>
<p align="center">
  <a href="#本地运行">快速开始</a> ·
  <a href="docs/applications.md">应用中心</a> ·
  <a href="docs/console.md">控制台</a> ·
  <a href="docs/client.md">C# 客户端</a> ·
  <a href="docs/api.md">HTTP API</a> ·
  <a href="docs/architecture.md">架构</a> ·
  <a href="docs/upgrade.md">升级</a>
</p>

一个订单服务可以向 Orbit 登记地址，调用方按环境和可用区查找健康实例。需要调整订单超时时间时，团队可以在同一控制台里查看配置差异、提交审批、向部分客户端发布，再决定全量生效或撤回。

![Orbit 运行概览，示例环境有 8 个服务、20 个实例，按可用区汇总健康状态](docs/images/overview.png)

*截图来自本地运行的 Orbit，使用演示数据。新建数据库只包含默认空间。*

## 从应用找到服务和配置

在 **应用中心** 按名称、编码、负责人、服务名或配置键搜索。点开「订单中心」，同一页就能查到谁负责、哪些实例健康、配置上次何时发布、哪些应用依赖它。下图按应用资料中声明的依赖画图，箭头从调用方指向被依赖方。要核实当前谁在监听，请查[订阅与监听](docs/streams.md)。

![订单中心的上游调用方、下游依赖、关联服务和实例](docs/images/topology.png)

[查看应用目录截图](docs/images/applications.png) · [手机页面](docs/images/mobile.png) · [订阅者列表](docs/images/subscriptions.png) · [集群写入状态](docs/images/consensus.png)

## 本地运行

安装 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) 和 Git。以下命令使用 Bash，在 macOS 或 Linux 上可直接运行。控制台随服务端启动，无需单独构建前端。

```bash
git clone https://github.com/smallpeanutbaby/Orbit.git
cd Orbit
dotnet restore Orbit.slnx --locked-mode
dotnet run --project src/Orbit -c Release --no-restore
```

打开 [本地控制台](http://127.0.0.1:8848)。默认使用 SQLite，数据保存在 `src/Orbit/data/orbit.db`。首次启动只接受本机请求，**本机进程都具有管理权限**。部署到共享环境前先[设置账号和授权](docs/identity.md)。

### 注册一个服务，再找到它

保留服务端终端，另开一个终端执行以下命令。示例登记的是一个持久实例，便于在控制台查看。它不会启动真正的订单服务，也无需占用 9080 端口。

```bash
base=http://127.0.0.1:8848
api=$base/api/v1
curl -fsS "$base/health"
curl -fsS -X POST "$api/instances" -H 'Content-Type: application/json' \
  -d '{"service":"orders-demo","ip":"127.0.0.1","port":9080,"zone":"east","ephemeral":false}'
curl -fsS "$api/services/instances?service=orders-demo&zones=east&availableOnly=true"
```

第一条请求返回 `"status":"UP"`，注册返回 HTTP 201，最后一条的 `items` 有一个地址 `127.0.0.1:9080`。打开 **服务发现 → orders-demo**，禁用该实例并重复最后一条请求，结果变成 `{"items":[]}`。重新启用后它会再次出现。

![服务发现中的分组、可用区、实例数和健康状态](docs/images/services.png)

### 发布和监听配置

在刚才的终端发布第一版配置。省略命名空间和分组时，Orbit 使用 `public` 和 `DEFAULT_GROUP`。

```bash
curl -fsS -X PUT "$api/configs" -H 'Content-Type: application/json' \
  -d '{"key":"orders-demo.yaml","format":"yaml","content":"timeoutMs: 1500","expectedRevision":0}'
curl -fsS "$api/configs?key=orders-demo.yaml"
```

记下响应中的 `revision`。它是全库递增的修订号，首个版本未必是 1。下方命令会提示你输入该数字，然后等待最多 30 秒。

```bash
read -r -p '输入刚才的 revision 数字，按回车开始监听 ' rev
curl -fsS -X POST "$api/configs/watch" -H 'Content-Type: application/json' \
  -d "{\"items\":[{\"key\":\"orders-demo.yaml\",\"revision\":$rev}],\"timeoutMs\":30000}"
```

在等待期间打开 **配置中心 → orders-demo.yaml**，把 `1500` 改成 `2500` 并提交。监听返回发生变化的键和新修订号。再次执行上面的 GET 即可读取新正文。若已超时，保留原修订号重新监听即可。

![配置中心按键、分组、格式和版本展示配置，正文按需加载](docs/images/configs.png)

### 在控制台把两项资源归到同一个应用

打开 **应用中心 → 新建应用**，填写编码 `orders-demo`、名称「订单演示」和负责人。在服务和配置区域分别选择或填写 `DEFAULT_GROUP` 下的 `orders-demo`、`orders-demo.yaml`，保存后从应用卡片进入详情。初次使用时，应用目录需要自己建档。仅注册一个实例不会自动创建应用。

[完整示例](docs/applications.md)包含两个相互关联的应用、HTTP 请求和 C# 代码。试用结束可先删除演示应用。删除资料会保留服务和配置，便于单独管理它们。

### 清理演示数据

只删除本次新建的两个演示资源。重复执行注册或首次发布遇到 HTTP 409，先确认已有对象是否属于本次演示。

```bash
curl -fsS -X DELETE "$api/instances?service=orders-demo&ip=127.0.0.1&port=9080&zone=east"
curl -fsS -X DELETE "$api/configs?key=orders-demo.yaml"
```

两次成功删除都返回 HTTP 204，终端没有正文。删除配置后仍可在回收站查看保留期内的历史。在服务端终端按 Ctrl+C 停机。

## 把 Orbit 接入项目

| 你要做的事 | 从这里开始 |
| --- | --- |
| 建立应用、关联团队与服务、查看上下游 | [应用中心](docs/applications.md) |
| 接收实例变化、查找监听配置的客户端 | [SSE 长连接与订阅目录](docs/streams.md) |
| 跨环境克隆配置、设置命名空间容量 | [配置克隆与配额](docs/capacity.md) |
| 接入 SQL Server 或验证 LocalDB | [SQL Server 操作指南](docs/sqlserver.md) |
| 启用 Raft 多数派确认、演练断连及主库交接 | [写入共识](docs/consensus.md) |
| 应用启动后注册、自动心跳、订阅地址变化、断网时使用有期限的快照 | [C# 客户端](docs/client.md) · [可运行示例](examples/DemoClient) |
| 使用其他语言调用，处理 403、404、409 和长轮询 | [HTTP 使用指南](docs/api.md) · [OpenAPI 契约](docs/openapi.yaml) |
| 允许开发者修改测试环境，允许应用只读某个配置键 | [个人账号、服务账号与资源授权](docs/identity.md) |
| 提交审批、灰度验证、批量迁移配置或轮换正文密钥 | [配置发布指南](docs/releases.md) |
| 让多个节点共用数据库，接入探活、指标和告警 | [运行手册](docs/operations.md) · [配置项](docs/settings.md) · [Compose 示例](deploy/compose.yaml) |
| 备份、跨区同步、提升备库、核对恢复结果 | [容灾演练](docs/recovery.md) |

### 发布变更时看什么

发布人提交候选版本，审批人对照稳定版本核对内容和基线。下图里的灰度申请只对携带匹配 `clientId` 的读取和监听生效。普通读取继续使用稳定版。完成验证后可以全量发布或撤销。

![发布审批列表展示灰度比例、申请人和审批状态](docs/images/releases.png)

## 部署边界

- **单机试用**默认用 SQLite。多主机部署选 PostgreSQL、MySQL 或 SQL Server，每个节点配置唯一的 `NodeId`。同一集群共用数据库、租约、密钥和审批策略。
- **多集群**通过 `ClusterId` 隔离业务键。共库管理员可以切换集群。需要独立管理权限或故障域时，使用独立数据库。实例的 `zone` 表示业务可用区。
- **可选写入共识**通过独立的 etcd 投票组确认当前数据库的写入权。成员不足多数时写入返回 503。默认部署无需 etcd。
- **主库故障**时，多个 Orbit 节点可能同时不可用。跨区功能按周期传递加密快照，切主前必须隔离旧主。最近一次快照之后的写入可能丢失。
- **版本升级**涉及数据库结构、配置概览字段和权限变化。升级前先按[升级清单](docs/upgrade.md)留存可回退的备份。

## 参与开发

运行以下命令需要 .NET 10 SDK、Python 3.10+ 和 Node.js 22+。默认验证使用临时数据库。

```bash
python3 tests/verify.py
node --test tests/*.test.cjs
```

[工程分层与调用链](docs/architecture.md) · [测试范围](docs/testing.md) · [压测方法](docs/performance.md) · [逐项审查与剩余限制](docs/review.md)
