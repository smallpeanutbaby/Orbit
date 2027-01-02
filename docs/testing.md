# 验证 Orbit

**简体中文** · [English](testing.en.md)

从仓库根目录执行。需要 .NET 10 SDK、Python 3.10+ 和 Node.js 22+。可选安装 PyYAML 以检查 OpenAPI 的解析结果。不要用生产连接串运行测试。

## 日常回归

```bash
python3 tests/verify.py
node --test tests/*.test.cjs
```

第一条命令清除外部业务和测试数据库变量，以锁定依赖执行 Release 构建、xUnit、架构和协议检查，再启动真实进程。每组用独立临时目录与回环端口。任一步失败时停止。第二条覆盖控制台的请求、文本差异、授权可见性、快捷跳转、应用排序、配置分页和[传输大小](../tests/config-transfer.test.cjs)。

| 你改动的功能 | 优先运行 | 着重看什么 |
| --- | --- | --- |
| 项目边界、类型和注释 | [architecture.py](../tests/architecture.py) | 项目引用方向、直接依赖、文件与命名空间 |
| 请求或响应契约 | [openapi_contract.py](../tests/openapi_contract.py) · [integration.py](../tests/integration.py) | 路径、方法、组件引用、真实响应和版本冲突 |
| 领域规则与客户端行为 | [Orbit.UnitTests](../tests/Orbit.UnitTests) | 过期边界、乐观锁、审批流、授权、缓存及故障切换 |
| 应用中心、依赖、配置容量 | [applications.py](../tests/applications.py) · [quota.py](../tests/quota.py) | 关联冲突、权限裁剪、源与目标修订校验、批处理回滚、加密计量 |
| 配置查找、批量删除和说明 | [catalog.py](../tests/catalog.py) | 明文和加密存储结果一致、无权读取的正文不泄露、整批删除或全部保留、说明随导出和克隆保留 |
| SSE 订阅与监听 | [streams.py](../tests/streams.py) · [sdk.py](../tests/sdk.py) | 跨节点事件、按模式订阅、撤销权限、断连清理、SDK 重连 |
| 服务设置与批量管理 | [services.py](../tests/services.py) | 整批成功或全部回滚、保护阈值在查询和推送中一致、权限与删除空间 |
| DNS 查询 | [resolver.py](../tests/resolver.py) | 两个节点答复相同的地址、端口和权重，长列表改用 TCP，错误内容和占满的连接不影响正常查询，数据库中断期间继续答复 |
| 断线后移除实例 | [connections.py](../tests/connections.py) · [hosting.py](../tests/hosting.py) | 进程崩溃后几秒内移除并通知订阅者，节点停机、迁移连接、数据库中断和大量连接同时断开时不误删，重新连接和重新注册后旧连接失效 |
| 节点内存中的读取 | [caching.py](../tests/caching.py) | 一边写入一边从两个节点读取，同一节点立即得到新内容，另一个节点落后不超过 1 秒。租约到期、灰度、撤销权限、进程停顿和数据库中断时不返回旧内容 |
| 数据库中断 | [outage.py](../tests/outage.py) | 需要外部数据库。断开和挂起时用副本读取，并发读取也不会超时，缺失的键返回 503，恢复后读到新值。三个节点同时断库时，应用仍能注册、续约和订阅，失联的实例照常移除，恢复后写回数据库，被隔离的节点停止响应。关闭这项功能后，所有节点都无法续约时租约暂停，仍有节点可用时照常计时 |
| Java、Go、Python、Node.js SDK | [sdks.py](../tests/sdks.py) | 四种语言执行相同的命令，核对读写、灰度标签、按模式订阅、续约、节点切换和副本 |
| 长时间运行 | [soak.py](../tests/soak.py) | 反复停止节点和数据库，核对配置不回退、通知不丢失、实例不误删、内存不增长 |
| 写入共识 | [consensus.py](../tests/consensus.py) | 需单独提供 etcd，真实选举、失去多数、恢复、交接后旧主拒写，没有配置共识的节点不能写入已绑定的集群 |
| 迁移与恢复 | [migration.py](../tests/migration.py) · [recovery.py](../tests/recovery.py) · [replication.py](../tests/replication.py) | 残缺旧库、跨批删除、类型漂移、密钥不符、快照损坏回滚、提升后写入 |
| 启动与数据库就绪 | [startup.py](../tests/startup.py) | 数据库晚于服务就绪时等待重试，密码错误立即退出。指定外部数据库时另测真实连接 |
| 多进程注册中心 | [cluster.py](../tests/cluster.py) | 跨节点续约、同版本并发写、同时发布时各自的结果和历史、集群隔离、停机和重启 |
| 越权与攻击输入 | [security.py](../tests/security.py) | 文档中的每个接口都要求令牌、受限账号无法读写其他资源和其他空间的发布申请、合并后的请求不会串用账号、异常编码、重复字段和恶意正文、静态文件不能越出目录、登录失败记录、数据目录权限 |
| 反向代理与登录来源 | [proxy.py](../tests/proxy.py) | 同源校验、Secure Cookie、按客户端限流、伪造转发头和错误配置 |
| 默认认证 | [authentication.py](../tests/authentication.py) | 自动生成管理员密码、账号和密码须匹配、多进程同时首次启动、外部数据库与匿名访问的启动限制 |
| 身份与配置治理 | [identity.py](../tests/identity.py) · [releases.py](../tests/releases.py) | 票据撤销、授权分页、审批竞态、加密轮换、导入回滚 |
| 运行保障 | [operations.py](../tests/operations.py) | 精简概览、审计游标、HTTP、TCP 和 MySQL 探活切换、流量上限、运行设置、告警、退役、跨集群策略和跟踪 |
| C# 接入 | [failover.py](../tests/failover.py) · [sdk.py](../tests/sdk.py) | 冷启动、重连、实例重建和保留用户编辑。暂停进程的测试依赖 POSIX 信号 |
| 宿主接入 | [Extensions](../tests/Orbit.UnitTests/Extensions) · [hosting.py](../tests/hosting.py) | 正文格式、热更新、删除与错误正文、断网启动、随宿主注册和注销、按服务名调用与故障切换 |
| NuGet 与网关 | [packages.py](../tests/packages.py) · [Orbit.GatewayTests](../tests/Orbit.GatewayTests) · [gateways.py](../tests/gateways.py) | 在仓库外只使用 NuGet 包编译示例，检查服务范围、真实转发、权重比例和断线期间持续转发 |

单独运行时先构建 `dotnet build Orbit.slnx -c Release`。例如 `python3 tests/operations.py` 或 `dotnet test tests/Orbit.UnitTests -c Release --no-build --filter FullyQualifiedName~Configuration`。进程测试使用真实时钟，机器负载过高时先检查节点是否在超时预算内启动，避免通过放宽断言掩盖业务故障。

## 额外环境验证

- [SQL Server](sqlserver.md) 在 Windows 上执行 `pwsh -File tests/sqlserver.ps1`，使用临时 LocalDB，先验证 SQLite 恢复和提升，再运行多进程套件。LocalDB 只接受本机管道连接，数据库中断的用例须设置 `ORBIT_TEST_CONNECTION_STRING`，连接正式版本的 SQL Server 运行。
- [etcd](consensus.md) 设置 `ORBIT_ETCD` 指向本地 etcd 服务端程序，运行 `python3 tests/consensus.py`。设置 `ORBIT_TEST_PROVIDER` 后改用外部数据库，只运行共用数据库的用例。默认 SQLite 验证不依赖 etcd。

## PostgreSQL 与 MySQL

以下示例从本机环境读取专用库连接串。常规多节点测试会保留生成的命名空间、账号和审计。SQLite 文件内的明文检查只在默认测试中执行。

```bash
set -e
for provider in PostgreSQL MySQL
do
  export ORBIT_TEST_PROVIDER="$provider"
  if [ "$provider" = PostgreSQL ]; then
    export ORBIT_TEST_CONNECTION_STRING="${PG_TEST_DSN:?set a dedicated PostgreSQL database}"
  else
    export ORBIT_TEST_CONNECTION_STRING="${MYSQL_TEST_DSN:?set a dedicated MySQL database}"
  fi
  for suite in startup cluster identity releases services operations applications quota catalog streams outage
  do
    python3 "tests/$suite.py"
  done
done
unset ORBIT_TEST_PROVIDER ORBIT_TEST_CONNECTION_STRING
```

[跨库迁移用例](../tests/portable.py)需要**全新、空白、独占**的目标数据库。下面的示例指定两个目标。也可提供 `ORBIT_TEST_FRESH_SQLSERVER`。该测试会应用快照、提升数据库并继续写入，不能复用已有业务库。缺少显式环境变量时跳过。

```bash
ORBIT_TEST_FRESH_POSTGRES="${PG_EMPTY_DSN:?set a fresh database}" \
ORBIT_TEST_FRESH_MYSQL="${MYSQL_EMPTY_DSN:?set a fresh database}" \
python3 tests/portable.py
```

这项测试将中文配置、不同换行风格、删除标记、待审申请、应用、容量与持久实例从 SQLite 迁到 PostgreSQL，再迁到 MySQL。在每个目标重复应用同一快照，确认可提升、临时实例未复制、新的审计和版本号继续递增。

## 其他语言的 SDK

需要 Python 3.9+、Node.js 18+、Go 1.21+、JDK 17+ 和 Maven。先构建服务端 Release，再运行全部语言，或只指定其中几种。

```bash
dotnet build src/Orbit -c Release
python3 tests/sdks.py
python3 tests/sdks.py python node
```

## 长时间运行

[soak.py](../tests/soak.py) 让两个节点持续承受读写、监听和心跳，同时轮流强制结束节点、断开数据库。读取轮流经过两个节点，落后其他节点的写入超过 1 秒就算失败。默认运行 1 分钟，用 `--minutes` 延长。没有指定外部数据库时使用 SQLite，只测试节点故障。

```bash
python3 tests/soak.py --minutes 60
```

## 页面与运维验收

1. 按[快速入门](quickstart.md)运行，确认停用实例后发现结果变空，配置变更后监听返回新版本。验证页面刷新、切换空间和错误提示。
2. 同时打开两个页面，使用旧表单编辑同一个实例或配置。后一次旧版本提交应返回 409，刷新后保留先前写入。
3. 使用受限账号验证无法访问其他键和空间。批准灰度后分别查看普通读取与带客户端标识的结果，取消后验证稳定版恢复。
4. 暂停一个节点，观测其超时、恢复和客户端重新注册。数据库故障用独立的[恢复演练](recovery.md)验证，分别记录快照时间与恢复读写的时间。
5. 在运行概览中分别准备健康、禁用、零权重和不健康实例，核对服务分布、图例和明细。为两个分组注册同名服务，确认点击同一区域的不同服务行会显示各自的实例。
6. 在应用中心按团队筛选并切换到列表，确认结果不变。收起侧栏后刷新页面，检查布局偏好仍然生效。切换到手机宽度，使用抽屉导航打开配置中心。
7. 在概览页切换明暗主题，刷新确认偏好保留。用只读账号按 Ctrl+K 搜索“账号与授权”，确认不出现无权限入口。禁用浏览器存储后再试，页面应能切换主题与视图。
8. 在登录页切换到英文，登录后确认顶栏和导航显示英文。刷新页面确认语言偏好保留，再用顶栏切回中文。禁用本地存储后应仍能在当前页面切换语言。
9. 用[本地压测](performance.md)对比相同负载下的延迟和内存。需要模拟上千个实例时运行 `python3 tests/fleet_load.py`。两者都不能代替目标环境的容量测试。

[GitHub Actions](../.github/workflows/verify.yml) 还会运行三节点共识演练、校验 Compose、构建镜像并启动 PostgreSQL、MySQL 和 SQL Server 测试。每次提交的运行结果请查看该次提交的检查记录。

## 可单独复现的检查

- `python3 tests/documentation.py` 检查仓库相对链接、代码块、各指南的版本号和截图。它不会向外部网站发送请求。
- `python3 tests/migration_load.py` 在本机生成 2 万条旧格式配置修订。测试只使用临时目录，耗时取决于磁盘和并发负载。
- `promtool check rules deploy/prometheus/orbit.rules.yml` 解析七条告警规则，`promtool test rules deploy/prometheus/orbit.rules.test.yml` 用样本数据检查推送和限流告警何时触发。阈值和通知仍需在实际采集环境调试。
