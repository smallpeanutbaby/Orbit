# Orbit 0.0.1 功能差距审查

**简体中文** · [English](comparison.en.md)

[项目首页](../README.md) · [工程复查与上线条件](review.md) · [测试矩阵](testing.md) · [接口清单](openapi.yaml)

本次对比以 [Nacos 3.3.1 开源发行版](https://github.com/alibaba/nacos/releases/tag/3.3.1)和 3.3 系列官方手册为准。Orbit 从 [开发版 0.5.0 的代码](https://github.com/smallpeanutbaby/Orbit/commit/8c4e75d5179655638a76e868d4aec8f38809d6b8)复查，表内包含本轮修正。官网 `latest` 链接会随版本变化。

按用户能完成的操作比对，保留 Orbit 的独立 API、客户端和数据库架构。排除 AI、MCP、插件体系和商业版。生态工具与实验功能单列。依据包括公开契约、服务端实现、客户端、控制台、自动化测试和针对性复现。未运行 Nacos 对照集群，未覆盖所有参数组合或生产负载。

- **已实现**　核心操作可用，协议和限制仍可能不同。
- **部分**　已有相关功能，但表中所列场景仍不可用。
- **未实现**　当前公开接口与实现中未找到对应能力。
- **设计差异**　对外目标有重叠，数据路径和故障表现不同。

## 复查结果

下表统计本文选取的 39 个操作场景。它们的工作量和影响不同，不能据此推算产品完成百分比。实验性业务锁和外围生态集成另列。

| 范围 | 已实现 | 部分 | 未实现 | 设计差异 |
| --- | ---: | ---: | ---: | ---: |
| [服务发现与客户端](#服务发现与客户端) | 4 | 8 | 2 | 0 |
| [配置发布、应用与访问控制](#配置发布应用与访问控制) | 3 | 9 | 3 | 1 |
| [集群、运维和部署](#集群运维和部署) | 1 | 5 | 2 | 1 |
| 合计 | 8 | 22 | 7 | 2 |

**尚无直接实现的七项**包括服务模糊订阅、内置 DNS、配置业务元数据维护、批量删除配置、配置模式订阅、运行时运维调整、独立控制台与按模块启动。同键多个灰度候选、可复用角色等缺口列在“部分”中。

## 选型前先确认

| 如果业务依赖 | 当前影响 | 建议验收条件 |
| --- | --- | --- |
| 大面积网络故障时仍返回一部分实例 | [保护阈值](api.md#保护阈值)默认关闭。临时实例超过过期时间后仍会移除，保护在此之后无效 | 为核心服务设置阈值，并按可接受的网络中断时长调整过期时间，再演练一次 |
| 同一配置同时试用两个新版本 | 每个键同时只有一个灰度候选，可以指定 IP、标签和比例 | 确认单个候选能满足发布流程 |
| 按团队复用权限 | 当前每个账号分别配置授权 | 多人绑定同一角色，修改或撤权能同时作用于查询、写入和长连接 |
| 入口扩容后主动分流 | 现有订阅会留在原入口直到连接重建 | 可停止接入、按节点排空、观察重连与推送失败率 |
| 共享数据库短时中断仍能发现新实例 | 中断期间只能读取配置。实例无法注册和续约，客户端沿用已有的列表 | 先明确可接受的数据陈旧时间和恢复目标，再执行断库及切换演练 |

## 服务发现与客户端

| 能力 | 结论 | Orbit 的实现与边界 |
| --- | --- | --- |
| 单实例注册与发现 | 已实现 | [注册用例](../src/Orbit.Application/Naming/Registry.cs)支持 IPv4/IPv6 端点、条件编辑、心跳、过期、注销与按可用区发现。HTTP 查询和 SSE 默认包含未过期的停用实例，消费流量时应传 `availableOnly=true`。C# SDK 默认已开启该过滤。 |
| 独立服务与可用区管理 | 部分 | [服务列表](../src/Orbit.Infrastructure/Persistence/InstanceRepository.cs)由未过期实例去重生成。可以为还没有实例的服务保存保护阈值和说明，不能维护服务级元数据或单独配置可用区。应用中心的服务关联只是声明。 |
| 临时与持久生命周期 | 部分 | [持久性](../src/Orbit.Domain/Naming/Instance.cs)按实例设置，同一服务可混用两种实例。Nacos 按服务约束类型。Orbit 用共享库时间和集群统一租期，缺少单实例续约参数、连接关闭即回收的托管模式。 |
| 批量实例管理 | 已实现 | [批量接口](../src/Orbit/Http/Naming/InstanceEndpoints.cs)一次注册、更新或注销最多 100 个实例，整批成功或全部回滚，控制台可以勾选后操作。元数据按实例整体替换，不能只改一批实例中的某个键。 |
| 持久实例探活 | 部分 | [探测目标](../src/Orbit/Hosting/ProbeTarget.cs)由部署方逐地址配置 HTTP(S)，支持连续成功与失败阈值。缺 TCP、MySQL 检查和可用区级探测策略。 |
| 运维元数据与摘流 | 部分 | [实例补丁](../src/Orbit.Domain/Naming/InstancePatch.cs)提供字典整体替换。没有独立的运维覆盖层、同名键优先级与撤销覆盖后恢复原值的机制。托管租约和运维编辑的冲突见下文。 |
| 服务保护阈值 | 已实现 | [服务设置](../src/Orbit.Domain/Naming/ServiceSettings.cs)可按服务指定健康比例，低于阈值时查询和订阅会同时返回不健康的实例，并标明保护已生效。停用和零权重的实例始终不返回。 |
| 选址与订阅过滤 | 部分 | [客户端](../src/Orbit.Client/Services/ServiceSelector.cs)按可用区和可用性筛选，按权重选择一个实例，并暂时避开连接失败的地址。YARP、Ocelot 和 `HttpClient` 也可按权重分流，连接失败时自动换实例。缺少按 IP 模式、元数据条件筛选回调的能力。 |
| 精确订阅与重连 | 已实现 | [服务流](../src/Orbit/Http/Streaming/StreamEndpoints.cs)发送首次快照与后续变更，[SDK](../src/Orbit.Client/Http/EventStream.cs)在断线后退避重连。慢连接只保留最新快照，不能据此回放全部历史。 |
| 模糊订阅 | 未实现 | [订阅目标](../src/Orbit.Domain/Streaming/StreamTarget.cs)按单个资源确定。缺少按服务名、组名模式接收服务新增或删除事件的接口。此处比较的是服务目录变化。 |
| 订阅与发布诊断 | 部分 | [连接目录](../src/Orbit.Application/Streaming/SubscriptionFilter.cs)支持按应用、资源、分组与类型查询活动连接。缺少全体注册客户端清单、按客户端查询发布内容、由服务反查发布端及负责节点的完整视图。 |
| 容灾与推空保护 | 部分 | [快照](../src/Orbit.Client/Snapshots/SnapshotStore.cs)可在网络异常时提供限时旧值。缺少人工切入本地应急路由、启动时预载缓存、忽略空推送和独立后台对账开关。SSE 断线会显式返回标记为过期的空列表，`ServiceSelector`、`HttpClient` 和两个网关适配包则沿用最后的地址。 |
| 节点寻址与客户端指标 | 部分 | [传输层](../src/Orbit.Client/Http/OrbitTransport.cs)对固定地址列表进行集群校验与切换。缺动态地址服务器刷新、客户端订阅数及发现请求失败数等专用指标。 |
| DNS 服务发现 | 未实现 | [发现接口](../src/Orbit/Http/Naming/ServiceEndpoints.cs)输出 HTTP 数据。没有内置 UDP/TCP 解析服务，也不能通过 A、AAAA、SRV 查询实例。 |

### 已复现的运维冲突与修复

在开发版 0.5.0 的 [8c4e75d](https://github.com/smallpeanutbaby/Orbit/commit/8c4e75d5179655638a76e868d4aec8f38809d6b8) 基线，使用临时 SQLite 库和真实 [DemoClient](../examples/DemoClient) 启动 `--managed`，对已注册的 `demo-orders` 保留地址与元数据，只把权重改为 17。下一次条件心跳返回 HTTP 409，演示程序退出码为 1。测试配置的 4.5 秒租期结束后，发现列表为空。

0.0.1 为新托管注册分配服务端标识。遇到编辑冲突后，[SDK](../src/Orbit.Client/Services/ServiceRegistration.cs) 只在核对实例键和注册标识后使用新状态标记续约，不会覆盖管理员的修改。删除后在相同地址重建会更换标识，旧会话会停止。参见[双节点回归](../tests/sdk.py)与[升级条件](upgrade.md)。手工注册没有此项托管保障。租约过期后重新注册使用 SDK 初始设置，之前的运维覆盖不会自动恢复。

### 服务与客户端核对依据

- [Nacos 3.3.1](https://github.com/alibaba/nacos/releases/tag/3.3.1) · [服务模型](https://nacos.io/docs/latest/manual/user/naming/overview/) · [生命周期](https://nacos.io/docs/latest/manual/user/naming/instance-lifecycle/) · [健康与元数据](https://nacos.io/docs/latest/manual/user/naming/health-and-metadata/) · [订阅与运维](https://nacos.io/docs/latest/manual/user/naming/subscription-and-ops/) · [管理接口第 2 节](https://nacos.io/docs/latest/manual/admin/admin-api/)
- [各语言 SDK](https://nacos.io/docs/latest/manual/user/overview/other-language/) · [客户端选址与批量操作](https://nacos.io/docs/latest/manual/user/java-sdk/usage/) · [运行参数](https://nacos.io/docs/latest/manual/user/java-sdk/properties/) · [寻址](https://nacos.io/docs/latest/manual/user/addressing/) · [客户端指标](https://nacos.io/docs/latest/manual/user/java-sdk/metrics/)
- [DNS](https://nacos.io/docs/latest/ecology/use-nacos-with-native-dns/) · [Prometheus 服务发现](https://nacos.io/docs/latest/ecology/use-nacos-prometheus-sd/) · [Kubernetes 同步](https://nacos.io/docs/latest/ecology/use-nacos-controller-to-sync-service/) · [Istio](https://nacos.io/docs/latest/ecology/use-nacos-with-istio/) · [实验性分布式锁](https://nacos.io/docs/latest/experimental/distributed-lock/)

## 配置发布、应用与访问控制

| 能力 | 结论 | Orbit 的行为与差距 | 复核入口 |
| --- | --- | --- | --- |
| 单条配置读写 | 已实现 | 空间、分组、键共同定位配置。发布和删除可指定期望修订号，冲突返回 409。支持 JSON、YAML、XML、Properties 语法校验 | [变更规则](../src/Orbit.Domain/Configuration/Change.cs) · [发布测试](../tests/releases.py) |
| 历史、回滚和删除恢复 | 部分 | 每键最多保留 30 次变更，删除标记也占名额。按历史正文重新发布，回收站可找回。历史接口跳过删除标记，审批、灰度、操作者分散在其他记录中。缺按操作类型撤销、统一历史分页、发布说明与来源信息 | [历史查询](../src/Orbit.Infrastructure/Persistence/ConfigRepository.cs) · [恢复流程](../src/Orbit.Application/Configuration/ConfigurationCenter.cs) |
| 灰度规则 | 部分 | 已有审批、按 `clientId` 稳定百分比分桶、撤销与发布。每键同时只能有一个生效候选。可以[指定 IP、网段和标签](releases.md#指定-ip-或标签)。缺同键多候选和匹配优先级 | [命中规则](../src/Orbit.Domain/Configuration/Canary.cs) · [审批](../src/Orbit.Application/Configuration/ReleaseService.cs) |
| 配置业务元数据 | 未实现 | 配置摘要只有定位字段、格式、修订号和时间。缺配置说明、标签、用途、生效范围和 Schema 的维护，以及不改正文的元数据更新。应用归属由应用中心单独管理 | [配置摘要](../src/Orbit.Domain/Configuration/ConfigMetadata.cs) · [写入字段](../src/Orbit/Http/Configuration/PublishConfig.cs) |
| 配置检索 | 部分 | 已有精确分组、键名子串、删除状态和分页。缺按正文、应用、类型、标签组合搜索，缺分组和键的通配模式 | [过滤条件](../src/Orbit.Application/Configuration/ConfigFilter.cs) · [查询实现](../src/Orbit.Infrastructure/Persistence/ConfigRepository.cs) |
| 批量迁移 | 部分 | 分页导出 JSON，按目标修订号批量导入，每批 1 至 100 条，失败整批回滚。支持单键跨空间克隆。缺勾选多条导出、ZIP 批量处理、批量克隆、跳过冲突及逐条结果 | [目录接口](../src/Orbit/Http/Configuration/CatalogEndpoints.cs) · [克隆](../src/Orbit.Application/Configuration/ConfigManagement.cs) |
| 批量删除 | 未实现 | 删除接口只接受一个配置键，导入明确拒绝删除项 | [配置接口](../src/Orbit/Http/Configuration/ConfigEndpoints.cs) |
| 容量管理 | 部分 | 有命名空间的正式版键数、UTF-8 正文总字节数上限。单条固定 256 KiB。缺集群总数、分组配额和按范围配置单条大小上限 | [配额规则](../src/Orbit.Domain/Configuration/ConfigQuota.cs) · [配额与并发测试](../tests/quota.py) |
| 指定键监听 | 已实现 | 单键 SSE、批量长轮询、客户端断线重连。通知包含修订号与删除状态，调用方按需读取正文 | [C# 配置客户端](../src/Orbit.Client/Configuration/ConfigClient.cs) · [进程测试](../tests/streams.py) |
| 模式订阅 | 未实现 | 可以监听尚不存在的明确键，不能用模式跟踪一组未来新增或删除的键 | [监听参数](../src/Orbit/Http/Configuration/WatchRequest.cs) |
| 监听诊断 | 部分 | 可按资源和应用查活跃连接、身份和所在节点。缺按订阅端 IP 反查及其持有版本的对比。看到连接不代表业务进程已应用新配置 | [目录字段](../src/Orbit.Application/Streaming/Subscription.cs) · [查询条件](../src/Orbit.Application/Streaming/SubscriptionFilter.cs) |
| 离线读取 | 部分 | .NET 客户端可在远端故障时使用有时效的快照。缺独立的人工应急覆盖文件及本地优先读取策略 | [快照实现](../src/Orbit.Client/Snapshots/SnapshotStore.cs) · [读取逻辑](../src/Orbit.Client/Configuration/ConfigClient.cs) |
| 配置读缓存 | 设计差异 | Orbit 从事务快照读取正式配置，数据库中断时使用节点内存中的[副本](operations.md#数据库中断时继续读取配置)，默认最长 30 分钟，节点重启后丢失。没有服务端逐项落盘的查询缓存或强制刷新该缓存的操作。数据库灾备快照与客户端离线快照用途不同 | [读取流程](../src/Orbit.Application/Configuration/ConfigurationCenter.cs) · [数据访问](../src/Orbit.Infrastructure/Persistence/ConfigRepository.cs) |
| 命名空间 | 部分 | 支持创建、描述编辑、非默认空空间删除与隔离。缺独立显示名、自动生成 ID 和空间列表内的数量及配额汇总。当前需按空间单独读取用量 | [空间接口](../src/Orbit/Http/Management/ManagementEndpoints.cs) · [测试](../tests/cluster.py) |
| 用户和资源授权 | 部分 | 有个人与服务账号、停用、凭据轮换和撤销、配置及服务授权。固定角色或按授权推导读写角色。缺可复用的自定义角色、用户与角色的多对多绑定、角色级权限维护 | [账号操作](../src/Orbit/Security/AccountManagementEndpoints.cs) · [授权模型](../src/Orbit.Domain/Identity/Permissions.cs) · [测试](../tests/identity.py) |
| 独立应用目录 | 已实现 | 负责人、团队、关联资源、近期发布和显式声明的上下游。已核对 Nacos 的配置归属字段和应用筛选，未据此认定开源版另有等价的通用应用拓扑。Orbit 不自动从流量推导关系 | [应用聚合](../src/Orbit.Application/Applications/ApplicationCatalog.cs) · [图裁剪](../src/Orbit.Application/Applications/ApplicationGraph.cs) · [测试](../tests/applications.py) |

### 实测边界

- 在隔离的 SQLite 实例上写入 5 份各 220 KiB 的文本，导出后指定空的目标空间。一次回灌的 JSON 请求约 1.07 MiB，超过 [宿主的 1 MiB 请求上限](../src/Orbit/Program.cs)，返回 413。0.0.1 的[控制台](../src/Orbit/wwwroot/config-text.js)按实际 JSON 请求大小拆分，复测生成两份文件，逐份导入后 5 条正文均与源数据一致。直接 HTTP 提交仍有同样限制，跨文件不保证原子性。
- 设空间总量为 6 字节，两份现有配置分别为 2、4 字节。用当前修订号导入，先把第一份扩大至 4 字节再将第二份缩至 2 字节，返回 409 且未改变原数据。先缩后扩返回 200。该行为符合[逐项计量规则](capacity.md)。

### 配置与权限核对依据

- [发布记录](https://nacos.io/download/release-history/) · [控制台手册](https://nacos.io/docs/latest/manual/admin/console/)的配置中心和平台管理。
- [控制台 API](https://nacos.io/docs/latest/manual/admin/console-api/) 第 1.7 至 1.12、2.1 至 2.17 节，核对命名空间、业务字段、搜索、批量迁移、监听和历史。
- [运维 API](https://nacos.io/docs/latest/manual/admin/admin-api/) 第 3.16 至 3.18、3.25 至 3.28 节，核对容量、缓存刷新、元数据与灰度。
- [灰度发布](https://nacos.io/docs/latest/manual/user/config/gray-release/) · [发布、查询与监听](https://nacos.io/docs/latest/manual/user/config/publish-query-listen/) · [容量、历史和回滚](https://nacos.io/docs/latest/manual/user/config/ops-and-troubleshooting/) · [访问控制](https://nacos.io/docs/latest/manual/admin/auth/)。

## 集群、运维和部署

| 能力与对照出处 | Orbit 现状 | 用户影响及仓库证据 |
| --- | --- | --- |
| [多节点部署](https://nacos.io/docs/latest/manual/admin/deployment/deployment-cluster/) | 已实现。入口可水平扩容，节点独立续约。SQLite 可单机，多主机使用 PostgreSQL、MySQL 或 SQL Server | 节点故障可改连其他入口。同库可按集群 ID 隔离和切换。[集群测试](../tests/cluster.py) · [故障切换](../tests/failover.py) · [SQL Server](../tests/sqlserver.ps1) |
| [临时注册状态分发](https://nacos.io/docs/latest/manual/user/naming/overview/)与[内嵌库集群](https://nacos.io/docs/latest/manual/admin/deployment/deployment-cluster/) | 设计差异。Orbit 临时实例和持久资源都依赖共享 SQL。没有节点间临时注册状态同步，也不能由每台机器的本地库组成复制集 | 同一业务库不可达时，全部入口只能读取配置，写入和服务发现返回 503。外接 etcd 仲裁写入身份，业务行仍由 SQL 事务提交。[OrbitStore](../src/Orbit.Infrastructure/Database/OrbitStore.cs) · [实际断票演练](../tests/consensus.py) |
| [节点与共识运维](https://nacos.io/docs/latest/manual/admin/admin-api/) | 部分。可查节点、最近心跳、etcd 任期和成员、退役离线节点。不能更新节点扩展信息，无法在 Orbit 内主动转移领导者或移除投票成员 | 成员变更需通过外部集群或部署系统处理。[管理端点](../src/Orbit/Http/Management/OperationsEndpoints.cs) · [共识状态](../src/Orbit.Infrastructure/Consensus/EtcdConsensus.cs) |
| [连接排查与重平衡](https://nacos.io/docs/latest/manual/admin/admin-api/) | 部分。能查 SSE 和长轮询目录，尚无按连接查完整注册关系、单连接迁移、批量重定向和按负载重平衡 | 扩容后无法从控制台把已有长连接定向转移到新入口。[订阅端点](../src/Orbit/Http/Streaming/StreamEndpoints.cs) · [连接测试](../tests/streams.py) |
| [运行时调整](https://nacos.io/docs/latest/manual/admin/admin-api/) | 未实现。缺面向运维的动态日志级别、注册中心运行开关和节点地址源切换接口 | 依赖宿主和部署系统管理。[启动配置](../src/Orbit/Hosting/ServerOptions.cs) · [路由清单](openapi.yaml) |
| [探针与可观测性](https://nacos.io/docs/latest/manual/admin/monitor/) | 部分。已有 Prometheus、告警规则、跟踪号、数据库与长轮询耗时。就绪、存活和可读取分别有[独立探针](operations.md#数据库中断时继续读取配置)。缺推送次数和失败率、通知耗时、活跃连接与订阅指标 | 无法直接从指标判断推送是否延迟。[Readiness](../src/Orbit/Hosting/Readiness.cs) · [指标清单](../src/Orbit/Http/Management/Prometheus.cs) · [测试](../tests/operations.py) |
| [独立控制台](https://nacos.io/docs/latest/manual/admin/deployment/deployment-independent/)和[按模块启动](https://nacos.io/docs/latest/manual/admin/system-configurations/) | 未实现。缺独立控制台进程、仅启 API、仅启注册或配置的运行模式 | 前端静态资源与 API 同宿主，隔离管理流量需要额外部署措施。[程序入口](../src/Orbit/Program.cs) |
| [客户端寻址](https://nacos.io/docs/latest/manual/user/addressing/)和[运维 SDK](https://nacos.io/docs/latest/manual/admin/maintainer-sdk/) | 部分。C# SDK 可在固定地址间切换，缺地址服务器动态刷新和节点、连接等完整运维接口 | 入口扩缩容需借助稳定域名、负载均衡或重建客户端。[客户端](../src/Orbit.Client/OrbitClient.cs) · [传输层](../src/Orbit.Client/Http/OrbitTransport.cs) |
| [Kubernetes 部署](https://nacos.io/docs/latest/manual/admin/deployment/deployment-cluster/)和[配置 CLI](https://nacos.io/docs/latest/manual/admin/nacos-cli/) | 部分。提供 Dockerfile、Compose 和备份、恢复、提升等维护命令，未附 Kubernetes 部署清单、扩容演练及支持多环境的配置查询 CLI | 集群发布需自备编排，配置查询可使用 HTTP 或 SDK。[部署目录](../deploy/) · [维护命令](../src/Orbit/Hosting/RecoveryCommands.cs) |

### 容灾、实验与生态能力

- **跨区容灾**。Orbit 可定期传送加密快照并手工提升独立备库，存在复制间隔，切主仍需隔离旧主。Nacos [部署总览](https://nacos.io/docs/latest/manual/admin/deployment/deployment-overview/)仍将多集群模式列为 TODO，未将跨机房同步多写、零数据丢失或外部关系库自动切主算作 Nacos 的通用承诺。[复制测试](../tests/replication.py) · [切换手册](recovery.md)
- **业务分布式锁**。Nacos [3.3.0 发行说明](https://github.com/alibaba/nacos/releases/tag/3.3.0)列出分布式锁，[专项文档](https://nacos.io/docs/latest/experimental/distributed-lock/)仍标注实验性。Orbit 的内部事务锁和写入仲裁不开放给业务应用。[API 清单](openapi.yaml)
- **客户端生态**　Orbit 有 C#、[Java、Go、Python 和 Node.js SDK](sdks.md) 和 HTTP 契约。后四种没有发布到各语言的包仓库，也没有本地离线快照。未提供 [Prometheus HTTP 服务发现](https://nacos.io/docs/latest/ecology/use-nacos-prometheus-sd/)目标列表。已有的指标出口用于监测 Orbit 自身。
- **生态接入**　仓库未提供 [Spring Cloud、Dubbo](https://nacos.io/docs/latest/ecology/overview/)、[Istio 服务下发](https://nacos.io/docs/latest/ecology/use-nacos-with-istio/)、[异构注册中心同步](https://nacos.io/docs/latest/ecology/use-nacos-sync/)适配。NacosSync 属于独立组件。[Kubernetes 服务同步与控制器](https://nacos.io/docs/latest/experimental/ecosystem-integrations/)仍属实验能力，和 Kubernetes 部署本身分开评估。

建议优先验证三种业务场景。数据库暂时不可用时，应用重启后仍能读到配置。滚动升级时验证长连接能排空并重连。配置发布时可量化订阅者收到变更的延迟和失败率。
