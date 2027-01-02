# Orbit 0.0.6 架构与代码导航

**简体中文** · [English](architecture.en.md)

[首页](../README.md) · [HTTP 契约](api.md) · [部署参数](settings.md) · [测试](testing.md) · [代码审查](review.md)

Orbit 将服务注册、配置发布、账号管理和集群运维放在同一个 ASP.NET Core 进程里。一个进程就是一个节点。节点之间通过共享关系数据库读取已提交的状态，调用方通过 Orbit 的 HTTP API 使用这些能力。浏览器控制台与 .NET 客户端走同一组业务接口。

如果准备修改代码，从[调用链索引](#调用链索引)找到入口、用例和仓储。如果要判断故障会影响谁，先看[集群与数据边界](#集群与数据边界)和[表与恢复范围](#表与恢复范围)。

## 四条主要调用路径

| 操作 | 入口和用例 | 持久化与关键约束 |
| --- | --- | --- |
| 应用建档、拓扑与详情 | [ApplicationEndpoints](../src/Orbit/Http/Applications/ApplicationEndpoints.cs) · [ApplicationCatalog](../src/Orbit.Application/Applications/ApplicationCatalog.cs) | [ApplicationRepository](../src/Orbit.Infrastructure/Applications/ApplicationRepository.cs) 按声明批量查原表，应用资料不复制配置正文 |
| 克隆与配额 | [CatalogEndpoints](../src/Orbit/Http/Configuration/CatalogEndpoints.cs) · [ConfigManagement](../src/Orbit.Application/Configuration/ConfigManagement.cs) | [QuotaRepository](../src/Orbit.Infrastructure/Persistence/QuotaRepository.cs) 与稳定版在同一事务内更新。克隆的源版本来自独立只读快照 |
| SSE 与在线目录 | [StreamEndpoints](../src/Orbit/Http/Streaming/StreamEndpoints.cs) · [ChangeFeed](../src/Orbit.Application/Streaming/ChangeFeed.cs) · [Subscriptions](../src/Orbit.Application/Streaming/Subscriptions.cs) | 每个节点对每个集群运行一个变更读取循环，SSE 和长轮询共用。[StreamStore](../src/Orbit.Infrastructure/Streaming/StreamStore.cs) 持有短期连接记录并成批续约。[FeedReader](../src/Orbit.Application/Streaming/FeedReader.cs) 读取按名称和按[模式](streams.md#按模式订阅一批服务或配置)订阅的内容。慢消费者只保留最新状态 |
| 写入权确认 | [IWriteConsensus](../src/Orbit.Application/Clusters/IWriteConsensus.cs) · [EtcdConsensus](../src/Orbit.Infrastructure/Consensus/EtcdConsensus.cs) | [ConsensusRepository](../src/Orbit.Infrastructure/Consensus/ConsensusRepository.cs) 核对目标集群绑定，提交前检查主库身份并记录递增确认号 |

## 集群与数据边界

以下例子包含两个服务端集群。订单客户端可以在 alpha 的两个入口间切换。beta 与 alpha 共用数据库，数据分别按集群 ID 限定。快照只导出选定集群的数据。

```mermaid
flowchart TD
    A["订单客户端"] --> A1["alpha-1"]
    A --> A2["alpha-2"]
    B["库存客户端"] --> B1["beta-1"]
    A1 --> DB[("共享可写库")]
    A2 --> DB
    B1 --> DB
    DB --> W["alpha 快照写入器"]
    W --> F["加密快照文件"]
    F --> S[("alpha 专用备库")]
```

| 范围 | 生命周期和约束 |
| --- | --- |
| 服务端集群 `clusterId` | 决定数据归属。同一集群的节点使用同一可写库和业务租约策略。认证管理员可选择同库其他集群 |
| 入口节点 `nodeId` | 每个进程启动时生成会话 ID。入口身份、进程指标和告警始终来自接收请求的节点 |
| 业务空间 `namespaceId` | 限定服务、配置、发布申请和审计，也是多数业务写操作的互斥范围 |
| 分组与资源名 | 服务由 `group + service` 定位，配置由 `group + key` 定位。同名服务与配置分别授权 |
| 实例端点 | 在服务键下用 `zone + ip + port` 定位一个实例。可用区只影响端点选择 |

同库集群共享数据库故障范围和管理员信任范围。需要独立管理或故障隔离时，应分开数据库、访问凭据和密钥。服务端节点故障时，客户端可切换到同集群其他节点。主库不可用时，常规节点都无法继续完成需要访问主库的操作。SDK 可在配置允许的范围内使用带时间戳的旧快照。备库切换需先隔离原写入端，再显式提升，详见[恢复手册](recovery.md)。

## 项目依赖

实线表示 .NET 项目引用，虚线表示 HTTP 调用。业务规则集中在领域层。应用层通过接口定义自己需要的存储操作，Web 宿主在启动时绑定 Dapper 实现。

```mermaid
flowchart TD
    Demo["DemoClient"] --> SDK["Orbit.Client"]
    Ext["Orbit.Extensions"] --> SDK
    Yarp["Orbit.Yarp"] --> SDK
    Ocelot["Orbit.Ocelot"] --> SDK
    SDK -.-> Host["Orbit"]
    UI["浏览器控制台"] -.-> Host
    Host --> Infra["Orbit.Infrastructure"]
    Host --> App["Orbit.Application"]
    Host --> Domain["Orbit.Domain"]
    Infra --> App
    Infra --> Domain
    App --> Domain
    Tests["Orbit.UnitTests"] --> SDK
    Tests --> Ext
    Tests --> App
    Tests --> Domain
```

| 目录 | 负责什么 | 修改时先看 |
| --- | --- | --- |
| [src/Orbit.Domain](../src/Orbit.Domain) | 实例身份与健康、配置语法与版本条件、申请状态、授权规则 | 规则对临界值、重复输入、缺失资源如何处理 |
| [src/Orbit.Application](../src/Orbit.Application) | 组织一次业务操作，决定读写范围、事务内执行顺序和审计动作 | [Abstractions](../src/Orbit.Application/Abstractions) 中的会话与仓储接口 |
| [src/Orbit.Infrastructure](../src/Orbit.Infrastructure) | 连接、Dapper SQL、数据库时钟与锁、正文加密、升级和恢复 | [Database](../src/Orbit.Infrastructure/Database)、[Persistence](../src/Orbit.Infrastructure/Persistence)、[Schema](../src/Orbit.Infrastructure/Schema)、[Recovery](../src/Orbit.Infrastructure/Recovery) |
| [src/Orbit](../src/Orbit) | Web 入口、中间件、参数绑定、路由、托管任务和静态文件 | [Program.cs](../src/Orbit/Program.cs) 及 [ServiceRegistration.cs](../src/Orbit/Hosting/ServiceRegistration.cs) |
| [src/Orbit.Client](../src/Orbit.Client) | 独立 .NET SDK，负责节点选择、托管续约、订阅和可选离线读取 | [OrbitClient.cs](../src/Orbit.Client/OrbitClient.cs) 和[客户端说明](client.md) |
| [Orbit.Extensions](../src/Orbit.Extensions) | 可选适配层，提供 `IConfiguration` 配置源、依赖注入、随宿主注册和 `HttpClient` 服务发现 | [OrbitBuilder.cs](../src/Orbit.Extensions/OrbitBuilder.cs) 和[宿主接入](hosting.md) |
| [Orbit.Yarp](../src/Orbit.Yarp) · [Orbit.Ocelot](../src/Orbit.Ocelot) | 可选适配层，将 SDK 订阅结果转为网关目标列表。网关管理路由 | [服务范围](../src/Orbit.Client/Services/OrbitServiceTarget.cs) 和[网关示例](gateways.md) |
| [examples/DemoClient](../examples/DemoClient) | 注册、配置消费和退出清理的可运行示例 | [Program.cs](../examples/DemoClient/Program.cs) |
| [tests](../tests) | xUnit 单元测试、真实进程与数据库测试、前端测试及契约检查 | [验证入口](../tests/verify.py)及[测试矩阵](testing.md) |

[Directory.Build.props](../Directory.Build.props) 统一目标框架、版本及编译约束，[Directory.Packages.props](../Directory.Packages.props) 管理包版本。每个手写 C# 文件只声明一个同名顶层类型，命名空间随目录组织。公开接口生成 XML 文档。[架构测试](../tests/architecture.py) 检查解决方案、引用方向和源码布局，[接口契约测试](../tests/openapi_contract.py) 比对注册路由和 [OpenAPI](openapi.yaml)。这些检查不能代替真实数据库上的事务与并发测试。

## 调用链索引

按行从左往右读。每个模块的 HTTP 参数、应用用例和 SQL 写在不同文件中，领域对象负责判断规则。跨模块操作通过同一个数据库会话协作。

| 场景 | HTTP 或后台入口 | 应用与领域 | 存储 |
| --- | --- | --- | --- |
| 账号与授权 | [登录](../src/Orbit/Security/AccountEndpoints.cs) · [管理](../src/Orbit/Security/AccountManagementEndpoints.cs) | [IdentityService](../src/Orbit.Application/Identity/IdentityService.cs) · [Permissions](../src/Orbit.Domain/Identity/Permissions.cs) | [IdentityStore](../src/Orbit.Infrastructure/Identity/IdentityStore.cs) |
| 注册、续约与发现 | [实例](../src/Orbit/Http/Naming/InstanceEndpoints.cs) · [服务](../src/Orbit/Http/Naming/ServiceEndpoints.cs) | [Registry](../src/Orbit.Application/Naming/Registry.cs) · [Instance](../src/Orbit.Domain/Naming/Instance.cs) | [InstanceRepository](../src/Orbit.Infrastructure/Persistence/InstanceRepository.cs) |
| 持久实例探活 | [ProbeWorker](../src/Orbit/Hosting/ProbeWorker.cs) · [ProbeTarget](../src/Orbit/Hosting/ProbeTarget.cs) | [HealthWindow](../src/Orbit.Domain/Naming/HealthWindow.cs) · [Registry](../src/Orbit.Application/Naming/Registry.cs) | [InstanceRepository](../src/Orbit.Infrastructure/Persistence/InstanceRepository.cs) |
| 发布、恢复与批量变更 | [配置](../src/Orbit/Http/Configuration/ConfigEndpoints.cs) · [目录](../src/Orbit/Http/Configuration/CatalogEndpoints.cs) | [ConfigurationCenter](../src/Orbit.Application/Configuration/ConfigurationCenter.cs) · [Change](../src/Orbit.Domain/Configuration/Change.cs) | [ConfigRepository](../src/Orbit.Infrastructure/Persistence/ConfigRepository.cs) |
| 审批与灰度 | [发布申请](../src/Orbit/Http/Configuration/ReleaseEndpoints.cs) | [ReleaseService](../src/Orbit.Application/Configuration/ReleaseService.cs) · [ConfigRelease](../src/Orbit.Domain/Configuration/ConfigRelease.cs) | [ReleaseRepository](../src/Orbit.Infrastructure/Persistence/ReleaseRepository.cs) |
| 空间和概览 | [管理](../src/Orbit/Http/Management/ManagementEndpoints.cs) | [NamespaceService](../src/Orbit.Application/Namespaces/NamespaceService.cs) · [ConsoleService](../src/Orbit.Application/Operations/ConsoleService.cs) | [NamespaceRepository](../src/Orbit.Infrastructure/Persistence/NamespaceRepository.cs) |
| 成员续约与退役 | [NodeWorker](../src/Orbit/Hosting/NodeWorker.cs) · [运维](../src/Orbit/Http/Management/OperationsEndpoints.cs) | [ClusterManager](../src/Orbit.Application/Clusters/ClusterManager.cs) · [Member](../src/Orbit.Domain/Clusters/Member.cs) | [NodeRepository](../src/Orbit.Infrastructure/Persistence/NodeRepository.cs) |
| 审计分页 | [运维](../src/Orbit/Http/Management/OperationsEndpoints.cs) | [AuditEntry](../src/Orbit.Domain/Auditing/AuditEntry.cs) · [IOperationsQueries](../src/Orbit.Application/Abstractions/IOperationsQueries.cs) | [AuditRepository](../src/Orbit.Infrastructure/Persistence/AuditRepository.cs) |

### 请求如何获得身份

1. 设置了可信代理时，[TrustedProxyExtensions](../src/Orbit/Http/TrustedProxyExtensions.cs) 先还原浏览器使用的协议和来源 IP。[RequestBoundary](../src/Orbit/Http/RequestBoundary.cs) 再核对连接来源和同源条件，设置响应头与 `X-Trace-Id`。未写出响应时，它把业务失败转换为 Problem Details，并附上[错误码](errors.md)。业务错误码由领域层的 [ErrorCode](../src/Orbit.Domain/Common/ErrorCode.cs) 定义，认证和传输错误码由 [ApiErrorCode](../src/Orbit/Http/ApiErrorCode.cs) 定义。
2. 端点匹配后，[ScopeMiddleware](../src/Orbit/Security/ScopeMiddleware.cs) 检查路由元数据。显式提供的账号和密码优先于 Cookie。Cookie 访问受保护的写操作需要控制台标识。动态账号每次访问都重新读取入口集群内的授权，登录票据还要匹配当前账号版本。
3. 校验管理员切换集群的资格后，入口创建 `UserScope` 保存目标集群和实际操作人，同时保存独立的 `Permissions`。业务端点先把输入解析成资源键，再对同一份键授权和调用用例。账号的最高角色不能替代逐资源授权。
4. 批量写入和监听逐项检查。服务目录和配置分页查询先在数据库限定可见范围，再计算总数。概览只取配置元数据，按权限筛选实例、配置和空间，只有管理员会加载节点及审计。

动态账号的创建、改权和更换密码使用独立的身份仓储。凭据以摘要查找，账号资料可直接用于管理响应。变更时按当前版本比较并在同一事务追加审计。禁用和撤销清除旧凭据，已完成授权的在途请求可能继续执行。详见[身份与会话生命周期](identity.md)。

## 一次配置变更如何跨节点生效

下面以允许直接发布的集群为例。消费者持有修订号 7，在节点 B 监听。写入方将修订号 7 作为更新条件发给节点 A。两个节点通过数据库看到同一份提交结果。

```mermaid
sequenceDiagram
    participant W as 写入方
    participant A as 节点 A
    participant DB as 共享数据库
    participant B as 节点 B
    participant C as 消费者
    C->>B: 监听修订号 7
    B->>DB: 短事务读取当前版本
    W->>A: 提交变更并要求当前版本为 7
    A->>DB: 锁定空间并读取当前版本
    alt 基线已经改变
        A-->>W: 返回 409
    else 变更有效
        A->>DB: 同一事务写入修订和审计
        DB-->>A: 提交成功
        A-->>W: 返回本次提交的快照
        B->>DB: 新事务读取版本
        B-->>C: 返回变化键与修订号
        C->>B: 取回正文并应用
    end
```

**写入条件。** [Change](../src/Orbit.Domain/Configuration/Change.cs) 先核对期望版本，再检查大小、格式和实际变化。内容与格式都未变化时沿用原修订。删除记录占一个历史名额，当前不存在时对客户端表示为 0。批量导入在同一空间、同一事务执行，任一条失败即回滚。

**审批与灰度。** 强制审批时，直接变更入口拒绝写入。申请固定目标键和基线，审批或放量时重新校验。申请人不能审核或放量自己的申请。部分放量只在已有配置上生效。读取和监听共用[分桶规则](../src/Orbit.Domain/Configuration/Canary.cs)和[优先级](../src/Orbit.Domain/Configuration/CanarySet.cs)，先看客户端是否在[指定的 IP 或标签](../src/Orbit.Domain/Configuration/CanaryTargets.cs)之列，再用配置键与 `clientId` 分桶，选择同一候选版本。灰度游标只用于判断是否变化。撤销灰度无需回写稳定版，游标数值可以减小。完整流程见[配置发布](releases.md)。

**等待与通知。** 监听请求与 SSE 共用[变更读取循环](../src/Orbit.Application/Streaming/ClusterFeed.cs)，等待期间不单独查库。循环最多每 400 毫秒用一次查询比较各命名空间的最大审计编号，只重新读取有新提交的空间内被订阅的键。单次最多 256 个键、最长 30 秒。多次变更可以合并为一次通知。消费者成功应用后，应拿实际读取到的修订号继续监听。

**数据库中断时的读取。** 使用外部数据库的节点每 3 秒用[副本](../src/Orbit.Application/Outage/OutageMirror.cs)与数据库核对一次，只重新读取有提交的命名空间。读取单个配置时仍先访问数据库，失败或 3 秒没有响应才使用副本。副本中查不到的配置和密码一律按数据库不可用处理。副本只在内存中，密文到使用时才解密。

**断线移除。** [InstanceConnections](../src/Orbit.Application/Naming/InstanceConnections.cs) 为每个实例保存最近一条连接的标识。连接意外断开后等待片刻，在事务中核对标识没有变化、断开之后也没有心跳，才移除实例。两个时间都取自数据库，不受节点时钟影响。连接断开只用来提前移除，实例是否存在始终由租约决定。

**保护阈值。** 查询和订阅共用[同一个筛选器](../src/Orbit.Application/Streaming/InstanceFilter.cs)，由它计算健康占比并决定是否返回不健康的实例，两种入口的结果始终一致。

**数据库中断后的租约。** 中断期间应用无法续约，恢复后若照常判断，仍在运行的实例会一起过期。因此，当集群中所有节点连续三个心跳间隔都没有续约成功时，[会话](../src/Orbit.Infrastructure/Persistence/SqlSession.cs)不把这段时间计入租约，恢复后的第一次节点续约会让中断前健康的临时实例重新开始计时。只要还有一个节点能续约，租约就照常计时，因为应用可以改用那个节点。

**数据库中断时的注册与发现。** 节点每秒把实例登记读入[内存](../src/Orbit.Application/Outage/RegistryCopy.cs)，只重新读取有提交的命名空间。[RegistryOutage](../src/Orbit.Application/Outage/RegistryOutage.cs) 判断由谁响应请求：先访问数据库，失败后联系其他节点，确认没有节点能访问数据库、联系上多数节点，并收齐在线节点各自受理的变更，才改用内存。使用内存时，请求执行与平时相同的[应用逻辑](../src/Orbit.Application/Naming/Registry.cs)，只是[会话](../src/Orbit.Application/Outage/RegistryCopySession.cs)不同。

- 每个变更带有时间和节点标识，同一实例以时间较晚的为准，时间相同时比较节点标识，各节点最终得到相同结果。
- 注册在返回前最多等 1 秒，让其他节点先收到，应用随后访问任意节点都能查到自己。
- 第一条消息包含中断前最后几秒的变更。数据库切换到备库后丢失了其中的提交时，也会一起补回。
- 恢复后由各节点把变更[成批写回](../src/Orbit.Application/Outage/RegistryImport.cs)，并写入审计。数据库中已有更晚的变更时跳过。

## 事务、锁与健康状态

[OrbitStore](../src/Orbit.Infrastructure/Database/OrbitStore.cs) 实现 [IOrbitStore](../src/Orbit.Application/Abstractions/IOrbitStore.cs)。读写回调各自拥有连接和事务。[SqlSessionContext](../src/Orbit.Infrastructure/Persistence/SqlSessionContext.cs) 负责参数化命令、超时和取消，[SqlSession](../src/Orbit.Infrastructure/Persistence/SqlSession.cs) 为多个仓储提供同一数据库时间与租约策略。回调完成后先提交，再把结果返回上层。

| 操作 | 并发控制 | 原因 |
| --- | --- | --- |
| 创建或删除空间，变更配置、发布申请、注册与注销实例 | 按集群和空间取得 `orbit_guards` 互斥行 | 目标还不存在也能串行创建，检查空空间与写入数据不会交错 |
| 节点加入、续约、退役和账号变更 | 以空字符串作为集群管理锁的作用域 | 不同节点对同一集群管理记录的变更依次执行 |
| 实例心跳 | 只锁定实例行，跳过正被其他事务锁住的行 | 避免频繁续约与整个空间的业务写入争用同一把锁。跳过的实例随后单独等待，不拖慢同一批 |
| 清理过期实例和过期订阅 | 先不加锁查出候选，再按主键锁定或删除 | 与续约的加锁顺序一致。直接按时间条件删除会先锁索引，还会锁住相邻的正常记录，在 MySQL 上与心跳死锁 |
| MySQL 和 SQL Server 上的写入 | 指定按主键或记录键的索引定位，只锁命中的行 | 表较小时这两种数据库会改为扫描全表，SQL Server 的范围锁还会锁住相邻的键。两者都会让不同命名空间的写入互相等待并死锁 |
| 写入审计 | 先取得审计所属空间的互斥行，再分配编号。账号变更和节点退役写入 `public`，按先集群、后空间的顺序加锁 | 同一空间的编号按提交顺序递增，订阅可以用最大编号判断有无新提交 |
| 普通读取、总数和当前页 | PostgreSQL 和 MySQL 采用可重复读，SQL Server 使用快照隔离，数据库没有开启时改用可串行化，SQLite 使用延迟读事务 | 同一次操作内的多条查询看到一致快照 |

PostgreSQL、MySQL 与 SQL Server 的业务写事务使用读已提交，显式行锁在事务结束时释放。SQLite 写事务在开始时取得写权限，同一进程的写入按到达顺序排队。热点空间内不同键的写入仍会排队。概览虽然不加载配置正文，仍会读取空间中的实例和配置元数据。大规模查询优先选择分页接口，实测范围见[性能记录](performance.md)。

- **合并请求。** 同时到达的同类请求先经过 [MergedCalls](../src/Orbit.Application/Merging/MergedCalls.cs)，合并成一批后用一个事务完成。前一批还在执行时，新到达的请求放进下一批。空闲时立即执行，不会为了凑批而等待。每个请求仍得到自己的结果，一个请求不符合条件不影响其他请求。只有数据库出错时整批一起失败。各类请求的规则见[下表](#合并请求的规则)，效果见[性能记录](performance.md#合并读取和发布)。
- **减少往返。** 写事务开始时用一次往返取得锁、发布策略、数据库时间，以及要修改的实例或配置。这些内容在取得锁之后才读取，与分开查询的结果相同。不需要返回结果的写入先记下，随下一条查询或在提交之前一起发送。在 PostgreSQL 上，没有配置[写入共识](consensus.md)时，最后的写入和提交也一起发送，其中一条出错就不会提交。这样发布一个配置与数据库往返 3 次，注册和心跳各 2 次，读取配置和查询服务各 3 次。SQLite 在进程内执行，没有往返，读取不合并，写入也不延后。
- **节点租约**按节点键读取启动会话。集群内已有同名节点在续约时拒绝加入。旧记录没有续约，说明上次异常退出，等它到期后接管。进程发现会话已被替换时会停止服务。正常退出尝试释放租约，异常退出后按数据库时间超时。离线记录可由管理员显式退役。
- **临时实例**的健康和过期状态在读取时计算，不必等清理任务。续约、编辑和注销可使用 `expectedState` 校验原设置。标记忽略时间戳及临时健康波动，同样设置的删除重建可能得到相同标记。
- **持久实例**可由部署者指定固定的探活目标，用 HTTP、TCP 或 MySQL 检查。网络请求期间不持有数据库事务。连续成功或失败达到阈值后，写回时重新检查实例状态，避免覆盖更新的设置。

### 合并请求的规则

| 请求 | 哪些请求会合并 | 每批最多 | 最多同时执行 |
| --- | --- | ---: | ---: |
| 心跳 | 同一集群 | 500 个 | 1 批 |
| 注册、更新和注销实例 | 同一命名空间 | 100 个 | 1 批 |
| 发布和删除配置 | 同一命名空间 | 100 个 | 1 批 |
| 读取配置 | 同一集群 | 100 个 | 2 批 |
| 查询服务 | 同一命名空间的同一分组 | 200 个 | 2 批 |

- **顺序不变。** 写入按到达顺序处理。同一批内两次发布同一个配置时，后一次能看到前一次的结果，两次都有自己的修订号、历史和审计。版本冲突、超出配额或正在灰度只影响所在的请求。
- **不会因为合并读到旧数据。** 一批总是在其中的请求都到达之后才开始查询。没有声明[可以使用节点内存](#节点内存中的读取)的请求，发布成功后立即读取，一定得到新版本。
- **权限在合并之前检查。** 合并后的每一项仍带着各自的账号和灰度身份，审计记在各自名下。
- **损坏的数据不影响其他请求。** 某个配置无法解密时，服务端把这一批逐个重做，只有访问它的请求失败。连接中断时不重做，因为提交可能已经生效。

### 节点内存中的读取

读取配置和查询服务时，请求头 `Cache-Control: max-age=1` 表示可以接受 1 秒内的内容。节点用 [ReadCache](../src/Orbit.Application/Caching/ReadCache.cs) 保留最近读过的配置和实例列表，直接响应这类请求。没有这个请求头的请求仍然读取数据库。

| 情况 | 处理 |
| --- | --- |
| 本节点提交了变更 | 在写入返回成功之前使旧内容失效，同一节点之后的读取一定得到新内容 |
| 其他节点提交了变更 | 每 0.4 秒核对一次审计的最大编号，只使有变更的配置和服务失效 |
| 超过 1 秒没有核对成功，例如数据库中断、进程停顿或整机挂起 | 不再使用内存，改为读取数据库。核对失败时丢弃全部内容 |
| 数据库切换到缺少最近提交的备库 | 上次核对过的变更不再存在，丢弃该命名空间的全部内容。从旧主库读到的结果不保留 |
| 读取数据库期间发生了变更 | 这次的结果照常返回，但不保留 |
| 实例的租约 | 列表最多使用到最早可能失联的时刻。已有实例失联的服务不保留，每次读取数据库 |
| 正在灰度的配置 | 不保留，每次按客户端的身份读取。另一个节点刚开始的灰度，同样最多晚 1 秒 |
| 账号和权限 | 不使用内存，每次请求都查询数据库，撤销后立即生效 |
| 不存在的配置和没有实例的服务 | 不保留，新建后立即能读到 |

- **SDK 避开刚发生的变更。** SDK 在写入或收到通知后的 2 秒内不带这个请求头。因此经过负载均衡时，从一个节点收到通知，再从另一个节点读取，仍会得到通知的版本。
- **保留的时间和数量有限。** 每项最多保留 10 秒，一分钟没有人读取就移除，占用超过 [`Orbit__ReadCacheMb`](settings.md#节点内存中的读取) 时先移除最久没有读过的。没有人使用时不核对数据库。
- **直接修改数据库不会立即被发现。** 这样的修改没有审计记录，最多 10 秒后才会返回新内容。续约也没有审计记录，因此实例的 `lastBeat` 可能是 10 秒内的，健康状态不受影响。

## 表与恢复范围

| 表 | 负责的数据 | 单集群快照 |
| --- | --- | --- |
| `orbit_applications` | 应用资料、关联、依赖与编辑标记 | 包含 |
| `orbit_quotas` | 启用限额的空间和已用量 | 包含 |
| `orbit_services` | 服务的保护阈值和说明 | 包含 |
| `orbit_streams` | SSE 与批量监听连接租约 | 客户端重连后重建 |
| `orbit_fences` | 共识组、主库身份、已提交的确认号 | 包含 |
| `orbit_candidate` | 当前独立备库的交接标识 | 只由备库生成 |
| `orbit_profiles` | 审批模式与当前正文密钥指纹 | 每个集群启动时登记，写操作核对 |
| `orbit_schema` | 已完成的升级步骤 | 目标库初始化时建立 |
| `orbit_replica` | 数据库角色、备库来源和最近应用的快照时间 | 由目标库维护 |
| `orbit_clusters` | 集群模式、临时实例租约策略 | 在快照头核对来源和租约 |
| `orbit_guards` | 作用域互斥行 | 按需重建 |
| `orbit_nodes` | 入口地址、启动会话、最近续约和超时 | 新进程重新入群 |
| `orbit_spaces` | 显式空间和描述 | 包含 |
| `orbit_hosts` | 服务、端点、可用区、权重、元数据和最后心跳 | 仅持久实例 |
| `orbit_versions` | 当前配置、历史和删除记录 | 包含 |
| `orbit_releases` | 申请正文、基线、比例、指定的 IP 和标签、优先级、作者、审批人和状态 | 包含 |
| `orbit_accounts` | 账号、凭据摘要、会话版本、授权和使用的角色 | 包含 |
| `orbit_roles` | 自定义角色的说明、授权和版本 | 包含 |
| `orbit_events` | 操作者、动作、目标、时间和入口节点 | 包含 |

**启动与升级。** [Migrator](../src/Orbit.Infrastructure/Schema/Migrator.cs) 在接受请求前建立结构并核对数据库角色。SQLite 通过写事务串行迁移，PostgreSQL 使用事务级 advisory lock，MySQL 使用连接级命名锁，SQL Server 使用事务级应用锁。MySQL DDL 会隐式提交，建表操作可重复执行。[SchemaCheck](../src/Orbit.Infrastructure/Schema/SchemaCheck.cs) 检查必需列及类型，无法替代对既有库的索引、约束和数据质量核查。

**旧数据与密钥。** [LegacyImporter](../src/Orbit.Infrastructure/Schema/LegacyImporter.cs) 每批读取 64 个旧 SQLite 实例、32 条配置修订。修订倒序导入，最新删除记录会阻止更早的版本重新生效。旧表保留供核对。批次限制内存占用，导入仍在升级事务中执行。中断后未提交的工作需重做。[ReleaseSchema](../src/Orbit.Infrastructure/Schema/ReleaseSchema.cs) 对当前集群分批迁移需要更换正文密钥的行，不改变业务修订号。

**快照与切换。** [SnapshotWriter](../src/Orbit.Infrastructure/Recovery/SnapshotWriter.cs) 在一致的读快照下流式导出一个集群，完成落盘后替换目标文件。[StandbyDatabase](../src/Orbit.Infrastructure/Recovery/StandbyDatabase.cs) 在独立备库中应用整份快照并记录时间，拒绝回退。备库不会加入在线节点清单。上次快照之后的提交可能丢失，切换前应复核快照时效，切换后需重建临时注册并复查账号撤销记录。

## 控制台、SDK 与运行信号

[控制台目录](../src/Orbit/wwwroot) 随宿主发布。`api.js` 负责 HTTP 调用，`app.js` 管理会话和刷新，`views.js` 与 `editor.js` 负责列表和编辑。服务分布和可用率在 [overview.js](../src/Orbit/wwwroot/overview.js) 内使用同一份实例快照计算，服务列表的可用性筛选使用相同的判断规则。[applications.js](../src/Orbit/wwwroot/applications.js) 负责目录、拓扑和资源页签，关联编辑由 [relations.js](../src/Orbit/wwwroot/relations.js) 处理。

[概览](../src/Orbit/wwwroot/overview.js) 只展示当前身份可见的数据。空空间提供操作入口。

[navigation.js](../src/Orbit/wwwroot/navigation.js) 读取当前可见导航，负责快速跳转与主题切换。`i18n.js` 和 `messages.en.js` 提供中英文切换。`errors.en.js` 只翻译控制台收到的错误与告警，保留原有 HTTP 契约。浏览器保存布局、主题和语言偏好，语言选择存入 `orbit.ui.language`。账号、发布和运维操作分别放在 `accounts.js`、`releases.js`、`operations.js` 中。自动刷新开启时每 5 秒检查一次，后台标签、弹窗和未完成的请求会暂停刷新。前端权限用于控制可见操作，服务端仍独立校验。

[OrbitTransport](../src/Orbit.Client/Http/OrbitTransport.cs) 可在发出业务请求前核对入口集群。普通 GET 和实例续约遇到暂时故障时可切换入口，已发出的普通写入不会自动重放。[托管注册](../src/Orbit.Client/Services/ServiceRegistration.cs) 按返回间隔续约，确认租约丢失后重新注册。服务订阅有两条路径。`SubscribeAsync` 定期查询发现结果，`StreamAsync` 通过 SSE 接收最新快照并在断线后重连。启用[本地快照](../src/Orbit.Client/Snapshots)时，降级读取返回 `IsStale` 和 `CapturedAt`，由调用者判断能否使用。

`/health/live` 只确认进程能响应，`/health/read` 确认能读取配置。`/health` 同时检查本进程最近一次成功续约的时效、数据库中的节点会话归属和租约有效期。[RuntimeMetrics](../src/Orbit.Application/Operations/RuntimeMetrics.cs) 提供进程内计数、耗时分布和名为 `Orbit` 的 ActivitySource。[Prometheus 输出](../src/Orbit/Http/Management/Prometheus.cs)及当前告警只面向管理员。采集和排障步骤见[运行维护](operations.md)。
