# Orbit 0.3 代码审查与功能缺口

审查从 [0.2.0 基线](https://github.com/smallpeanutbaby/Orbit/commit/d9cb43349c3e29a20ae0d3d5cf925bcf6f545438) 开始，复查范围包括服务端各层、数据库、C# SDK、控制台、演示、部署与测试脚本。重点检查业务正确性、数据保留、故障行为及工程边界。以下优先级是对后续开发的建议。

**使用判断**　当前可在本机或同一管理团队的隔离环境试用服务发现、动态配置和多节点运行。若要求按团队隔离、数据库中断期间仍可发现服务，或对故障恢复时间有明确承诺，需先完成对应验证和补强。容量上限尚无测量数据。

## 已复现并在 0.3 处理

| 原问题与复现路径 | 影响 | 整改和回归证据 |
| --- | --- | --- |
| 演示运行期间将订单配置从 20 改到 50，再正常退出。原先读取当前配置得到 404 | 用户编辑被演示清理覆盖 | [发布用例](../src/Orbit.Application/Configuration/ConfigurationCenter.cs) 在同一事务返回快照。[示例](../examples/DemoClient/DemoConfiguration.cs) 只删除自己发布的版本。[进程测试](../tests/failover.py) 确认编辑内容仍为 50 |
| 两份管理表单读到相同权重，第二人将 2 改成 5，第一人提交旧表单，原值恢复成 2 | 新设置丢失，旧页面也能注销刚被他人编辑的地址 | [实例状态](../src/Orbit.Domain/Naming/Instance.cs) 和[写入校验](../src/Orbit.Application/Naming/Registry.cs) 在锁内比较设置。浏览器和[三节点测试](../tests/cluster.py) 均确认旧编辑与注销返回 409 |
| 首个服务端地址在示例启动前已离线，第二个入口正常，原示例第一次注册就退出 | 配置了多个地址仍无法冷启动 | [示例注册](../examples/DemoClient/DemoRegistration.cs) 先读健康状态选择可达地址。[冷启动测试](../tests/failover.py) 验证备用节点。选址后至写入前仍可能发生故障，普通写入保留单次提交语义 |
| API 写入含 CRLF 的正文，在网页不修改直接发布，原内容变为 LF | 配置字节和版本意外变化 | [文本处理](../src/Orbit/wwwroot/config-text.js) 原样保存原文，编辑单一换行风格的文件时保留该风格。真实浏览器和[单元测试](../tests/config-text.test.cjs) 已验证 |
| 选中的空命名空间在另一端被删除，服务器只返回 public，原页面仍列出已删除的空间 | 容易误判写入目标 | [刷新流程](../src/Orbit/wwwroot/app.js) 依服务端空间列表判断，清除旧快照并重新读取 public。已用真实浏览器验证 |
| 仅修改配置格式时，正文内容没有变化，原监听方式无法区分 | 消费者可能沿用错误格式 | [配置仓储](../src/Orbit.Infrastructure/Persistence/ConfigRepository.cs) 批量查询修订号，[HTTP 测试](../tests/integration.py) 覆盖格式变更与删除通知 |

## 架构与工程审查

- 原 `Operations.cs` 把六种类型放在同一文件。现在错误模型、审计、命名空间、节点成员分别归属独立领域模块，部署设置移到 [Application/Clusters](../src/Orbit.Application/Clusters)。[布局检查](../tests/architecture.py) 遍历解决方案内的 C# 项目，验证类型、文件名、目录和命名空间。
- 原单一会话用多个 partial 文件管理不同业务表。目前实例、配置、命名空间、节点、审计各有独立仓储，共用[事务上下文](../src/Orbit.Infrastructure/Persistence/SqlSessionContext.cs)。真实跨进程并发测试验证相同配置版本只允许一次提交。
- 业务接口、浏览器和 SDK 已使用同一组 [JSON 资源定义](openapi.yaml)。配置、服务、实例和管理端点有独立入口。客户端对读取和续约执行有限切换，不盲目重放配置变更。
- [默认验证脚本](../tests/verify.py) 清除外部数据库测试变量，常规验证使用临时 SQLite。外部数据库测试须明确选择专用测试库。
- 架构测试采用项目文件和手写源码约定检查直接引用，无法证明运行时依赖、查询成本或所有并发路径正确。编译期文档检查能发现缺失的公开注释，注释的含义仍需结合实现评审。

## 还缺哪些功能

优先级按影响排序。P0 是满足相应上线条件前的阻塞项，P1 直接影响可用性、扩展或维护成本，P2 可逐步改善日常体验。

| 优先级 | 缺口与影响 | 当前代码证据 | 建议验收标准 |
| --- | --- | --- | --- |
| P0 · 多团队共用 | 仅有共享角色。无法按人、空间或资源授权和追溯。空间会随数据写入出现，同库管理员可跨集群 | [角色](../src/Orbit/Security/Access.cs) · [请求范围](../src/Orbit/Security/ScopeMiddleware.cs) | 建立个人和服务身份、按资源授权、票据撤销。测试授权变更能生效，审计能关联到具体操作者 |
| P0 · 保存敏感配置 | 正文和历史持久化为明文。读取概览就会返回整个命名空间的正文 | [快照用例](../src/Orbit.Application/Operations/ConsoleService.cs) · [配置仓储](../src/Orbit.Infrastructure/Persistence/ConfigRepository.cs) | 拆分元数据与正文权限，列表默认不返回正文，接入托管密钥或外部秘密引用，覆盖历史与恢复路径。在此之前不要用它存生产密钥 |
| P0 · 有连续可用要求 | 节点共用一个可写库，服务端节点切换无法抵御主库不可用。当前就绪只看最近一次续约 | [存储事务](../src/Orbit.Infrastructure/Database/OrbitStore.cs) · [就绪判断](../src/Orbit/Hosting/NodeWorker.cs) | 明确允许中断时长与数据损失范围，在隔离环境演练数据库切换、备份恢复、业务读写和重新入群，记录实际恢复时长 |
| P1 | 客户端缺少托管心跳、过期后自动重注册、订阅式实例变化、本地快照和断网降级。地址列表也不核对服务端集群身份 | [SDK](../src/Orbit.Client/OrbitClient.cs) · [传输层](../src/Orbit.Client/Http/OrbitTransport.cs) | 提供可取消的后台生命周期，断网超过租期后能重建注册，混入其他集群的地址不能被选用，过期缓存需显式标识 |
| P1 | 持久实例没有主动探活。服务列表先读整个空间，控制台定时拉取全量快照，监听按请求周期查询库，热点命名空间的写入会排队 | [注册用例](../src/Orbit.Application/Naming/Registry.cs) · [控制台](../src/Orbit/wwwroot/app.js) | 支持可配置健康检查、数据库分页和按需读取。使用实际实例数和监听数压测，记录延迟分位数、连接池等待与内存 |
| P1 | 缺少指标、告警、分布式追踪与离线节点退役。每次服务端续约都查询当前集群节点列表 | [节点管理](../src/Orbit.Application/Clusters/ClusterManager.cs) · [节点仓储](../src/Orbit.Infrastructure/Persistence/NodeRepository.cs) | 监测续约失败、监听延迟、数据库耗时及冲突量。按节点键读取续约记录，节点退役不影响其他成员 |
| P1 | 初始化会建缺表，无法完整核验既有表结构或自动执行跨库迁移。旧库导入会批量读取历史，集群模式缺少租期变更流程 | [迁移器](../src/Orbit.Infrastructure/Schema/Migrator.cs) · [旧库导入](../src/Orbit.Infrastructure/Schema/LegacyImporter.cs) | 独立版本化迁移、结构校验和分批迁移，执行中断后可恢复。大库演练需记录峰值内存和时长 |
| P2 | 缺少灰度发布、审批、配置校验、批量导入导出与已删除配置的网页找回入口。审计只展示最近 100 条 | [配置规则](../src/Orbit.Domain/Configuration/Change.cs) · [审计查询](../src/Orbit.Infrastructure/Persistence/AuditRepository.cs) · [编辑器](../src/Orbit/wwwroot/editor.js) | 先做按键找回、分页审计与格式校验，再补发布审批和按目标分批生效。恢复与撤销均核对版本并留审计记录 |

## 尚未验证的边界

已验证三种数据库上的真实进程，桌面与窄屏控制台、示例客户端故障切换、SQLite 历史迁移及 0.2 到 0.3 的配置和持久实例读取。Compose 已通过配置校验。当前云端没有可用 Docker 引擎，未实测镜像构建和 Compose 启动。尚未验证生产负载、跨机房网络分区、真实主库故障切换、外部数据库的跨版本回退或全部浏览器。详情见[测试说明](testing.md)。
