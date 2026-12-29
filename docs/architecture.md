# Orbit 架构与工程约束

## 1. 编译期边界

每个层次对应独立的项目。图中的实线箭头表示项目引用，虚线表示进程间通信。

```mermaid
flowchart TD
    UI["浏览器控制台"] -. HTTP .-> Host
    Demo["DemoClient"] --> Client["Orbit.Client"]
    Client -. HTTP .-> Host["Orbit · Web 宿主"]
    Host --> App["Orbit.Application"]
    Host --> Infra["Orbit.Infrastructure"]
    Host --> Domain["Orbit.Domain"]
    Infra --> App
    Infra --> Domain
    App --> Domain
    Tests["Orbit.UnitTests"] --> App
    Tests --> Domain
    Tests --> Client
```

| 项目 | 决策与职责 | 扩展示例 |
| --- | --- | --- |
| Orbit.Domain | 实例身份、租约、健康与可用性、配置变更、版本冲突、节点存活 | 修改失联边界时先改领域断言 |
| Orbit.Application | 注册、续约、发现、发布、监听、命名空间和节点用例。定义数据访问接口 | 新增用例时先确定读写范围与事务边界 |
| Orbit.Infrastructure | Dapper SQL、数据库连接与事务、表结构、旧库升级、后台清理所需的 SQL | 新库驱动需实现建表、时钟、自增键、写入冲突及锁语义 |
| Orbit | 唯一装配入口。处理 HTTP 协议、参数、访问控制、登录、后台任务和静态资源 | 新增 HTTP 协议时复用应用用例 |
| Orbit.Client | 独立的 HttpClient 调用与有限节点切换，无服务端项目依赖 | 对接客户端时只引用该项目 |
| Orbit.UnitTests | 纯内存测试，假时钟与模拟 HTTP 消息处理器 | 在不启动数据库的情况下覆盖边界与失败路径 |

应用层持有存储接口，基础设施通过实现接口接入。每个读写回调使用自己的连接、事务和数据库时间，不能把事务内的对象保存到请求之外。依赖方向由 `tests/architecture.py` 检查。SDK 选择见 `global.json`，包版本在 `Directory.Packages.props` 中集中维护。变更依赖时运行 `dotnet restore Orbit.slnx --force-evaluate`，评审并一并提交锁文件。

### 源码导航

| 变更方向 | 输入适配 | 用例与约束 | 存储 |
| --- | --- | --- | --- |
| 服务实例 | [注册与续约](../src/Orbit/Http/Naming/InstanceEndpoints.cs) · [发现](../src/Orbit/Http/Naming/ServiceEndpoints.cs) | [Registry](../src/Orbit.Application/Naming/Registry.cs) · [Instance](../src/Orbit.Domain/Naming/Instance.cs) | [InstanceRepository](../src/Orbit.Infrastructure/Persistence/InstanceRepository.cs) |
| 配置版本 | [配置端点](../src/Orbit/Http/Configuration/ConfigEndpoints.cs) | [ConfigurationCenter](../src/Orbit.Application/Configuration/ConfigurationCenter.cs) · [Change](../src/Orbit.Domain/Configuration/Change.cs) | [ConfigRepository](../src/Orbit.Infrastructure/Persistence/ConfigRepository.cs) |
| 节点与租约 | [NodeWorker](../src/Orbit/Hosting/NodeWorker.cs) | [ClusterManager](../src/Orbit.Application/Clusters/ClusterManager.cs) · [Member](../src/Orbit.Domain/Clusters/Member.cs) | [NodeRepository](../src/Orbit.Infrastructure/Persistence/NodeRepository.cs) |
| 命名空间 | [管理端点](../src/Orbit/Http/Management/ManagementEndpoints.cs) | [NamespaceService](../src/Orbit.Application/Namespaces/NamespaceService.cs) · [Space](../src/Orbit.Domain/Namespaces/Space.cs) | [NamespaceRepository](../src/Orbit.Infrastructure/Persistence/NamespaceRepository.cs) |
| 概览与审计 | [请求范围](../src/Orbit/Security/ScopeMiddleware.cs) | [ConsoleService](../src/Orbit.Application/Operations/ConsoleService.cs) · [AuditEntry](../src/Orbit.Domain/Auditing/AuditEntry.cs) | [AuditRepository](../src/Orbit.Infrastructure/Persistence/AuditRepository.cs) |

[Program.cs](../src/Orbit/Program.cs) 确定启动顺序，[ServiceRegistration](../src/Orbit/Hosting/ServiceRegistration.cs) 装配用例和节点任务。[Deployment](../src/Orbit.Application/Clusters/Deployment.cs) 只描述部署参数。可预期业务失败由 [Fault](../src/Orbit.Domain/Common/Fault.cs) 携带原因，在 [RequestBoundary](../src/Orbit/Http/RequestBoundary.cs) 转换为 HTTP 状态和 Problem Details。

[OrbitStore](../src/Orbit.Infrastructure/Database/OrbitStore.cs) 实现 [IOrbitStore](../src/Orbit.Application/Abstractions/IOrbitStore.cs)。写用例只使用一次会话。五个仓储共用 [SqlSessionContext](../src/Orbit.Infrastructure/Persistence/SqlSessionContext.cs) 的连接、事务和取消令牌。[SqlSession](../src/Orbit.Infrastructure/Persistence/SqlSession.cs) 提供本次的数据库时间、目标集群策略和审计来源，阻止一次发布被拆到不同事务。

## 2. 服务端集群与业务可用区

```mermaid
flowchart TD
    C["客户端 A"] --> A1["alpha-1"]
    C --> A2["alpha-2"]
    D["客户端 B"] --> B1["beta-1"]
    A1 --> A["cluster_id = alpha"]
    A2 --> A
    B1 --> B["cluster_id = beta"]
    A --> DB[("同一关系数据库")]
    B --> DB
```

- **服务端集群**用 ClusterId 划分。alpha 两个节点访问同一组记录。beta 的同名服务、配置和节点使用独立的键。相同数据库中的管理员可通过控制台跨集群管理，普通读写账号固定在入口节点所属集群。独立安全域应使用独立数据库和密钥。
- **业务可用区**用实例的 `zone` 表示机房或地域。客户端用 `zones` 参数指定候选范围。单个实例的完整身份为服务端集群、命名空间、分组、服务名、可用区、IP 和端口。
- 服务端多节点与数据库容灾是独立问题。所有节点从同一权威数据库读写。数据库失效时，节点无法继续提供正常读写。不能把异步只读副本当作写入端点。跨主机部署应使用 PostgreSQL 或 MySQL，SQLite 的共享模式只供同机测试。

## 3. 一次发布如何跨节点生效

```mermaid
sequenceDiagram
    participant W as 写入客户端
    participant A as 节点 A
    participant DB as 共享数据库
    participant B as 节点 B
    participant R as 订阅客户端
    R->>B: 提交本地修订号
    B->>DB: 短事务批量查询修订号
    W->>A: 发布并附带期望版本
    A->>DB: 锁定命名空间，读取当前版本
    alt 版本冲突
        A-->>W: 409
    else 写入成功
        A->>DB: 更新版本、裁剪历史、写入审计并提交
        A-->>W: 已提交的配置快照
        B->>DB: 下一轮读取当前修订号
        B-->>R: 返回变化键和当前修订号
        R->>B: 读取最新正文
    end
```

PostgreSQL 和 MySQL 在读已提交的写事务中取得作用域行锁，SQLite 写事务在开始时获取写权限。每个命名空间的配置变更、注册和删除顺序执行。已存在实例的心跳仅锁定实例行。快照读取使用可重复读或 SQLite 读事务。不同键处于同一命名空间时写入也会排队，需用实际业务流量评估热点。

服务端每轮批量查询当前修订号，间隔最多 400 ms，单次最长等待 30 秒、最多 256 个键，等待期间释放连接。仅更改格式或恢复旧正文也会产生新修订。已删除和从未创建的键都表示为 0。监听返回的是当前差异，一次检查间隔内的多次写入可能合并成一次通知。应用新值后用实际读取到的修订号开始下一轮。

更新与注销实例时，控制台提交读取时的 `stateTag`。领域层从实例身份、设置和按键排序的元数据生成标记，忽略时间戳和临时实例的心跳健康波动。校验发生在取到写锁之后。由于相同设置可产生相同标记，此机制不能检测内容相同的删除重建。

## 4. 数据表

| 表 | 关键列 | 用途 |
| --- | --- | --- |
| orbit_schema | step_id | 结构与旧库导入标记 |
| orbit_clusters | cluster_id | 集群模式、实例超时策略 |
| orbit_guards | cluster_id、scope_id | 首次创建及命名空间变更的互斥行 |
| orbit_nodes | cluster_id、node_id | 地址、版本、启动会话、最近心跳、超时 |
| orbit_spaces | cluster_id、ns | 显式命名空间和描述 |
| orbit_hosts | host_key | 实例、服务集群、权重、元数据和心跳 |
| orbit_versions | revision、record_key、live | 当前内容与历史修订，删除时追加空值记录 |
| orbit_events | event_id | 角色、动作、目标、节点及时间，保留约 30 天 |

宿主启动时先建表再注册节点。PostgreSQL 用事务级 advisory lock，MySQL 用连接级命名锁，SQLite 用文件写事务。MySQL DDL 会隐式提交，建表采用可重复执行的语句。SQLite 0.1 升级保留原始修订号，先处理最新记录以避免恢复删除项。实例和配置的复合键先按有序字符串数组编码，再计算固定长度标识，查询同时约束服务端集群。参数值由 Dapper 绑定。

## 5. 节点和实例生命周期

- 节点加入时生成本次启动的会话 ID。同集群已存在同名在线节点时，新的集群节点拒绝启动。节点停止时释放租约，异常退出时由数据库时间判定离线。旧进程续约发现会话已更换时停止运行。节点列表保留离线记录。
- 每个节点定时续约，每三轮顺带清理过期实例和审计。请求路径独立判断实例状态，不依赖清理任务是否已运行。持久实例由管理者维护，临时实例需要客户端续约。
- 同集群节点必须使用相同的实例租约阈值和运行模式。集群模式下策略首次写入后受一致性检查约束。切换策略应在维护窗口内统一规划，不能通过单独修改一个节点完成。
- 客户端倾向于最近成功的节点。GET 和实例心跳 POST 遇到暂时的连接问题、超时或 502、503、504 时可切换到下一节点。普通写入和配置监听不自动重放。实例续约返回 404 后，调用方需决定是否重新注册。

## 6. 前端和访问范围

宿主直接提供静态文件。index.html 定义导航，api.js 管理 HTTP 合约，app.js 管理会话和刷新，views.js 渲染列表，editor.js 负责表单和历史，config-text.js 独立处理换行与差异。浏览器默认每 5 秒刷新，编辑窗口打开或页面不可见时暂停。写入权限由服务端校验。

角色令牌由部署环境提供。登录使用 ASP.NET Core 加密 Cookie，最长四小时。密钥目录需保护并备份，轮换令牌不等于撤销已经签发的全部 Cookie。审计中的操作者代表角色，无法区分共享账号下的个人。高频心跳不写入业务审计。配置正文与历史可由具备读权限的账号查看。
