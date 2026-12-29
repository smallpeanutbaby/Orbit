# 测试与验收

从仓库根目录执行，环境为 .NET 10 SDK 和 Python 3.10 以上版本。单元测试与 Python 集成测试可分开运行。

```sh
dotnet test tests/Orbit.UnitTests -c Release
python3 tests/verify.py
```

第二条命令检查依赖锁、编译 Release、执行 xUnit、检查分层，然后运行以下集成测试。任何命令失败都会停止。Windows 可用 `py -3` 代替 `python3`。进程中断测试依赖 POSIX 信号，在 Windows 上自动跳过。

| 范围 | 入口 | 核心断言 |
| --- | --- | --- |
| 单元测试 | tests/Orbit.UnitTests | 实例健康边界、权重、版本校验、修订号监听、节点会话、命名空间、客户端重试与取消 |
| 工程约束 | tests/architecture.py | 一文件一类型、命名空间、解决方案完整性、引用方向及依赖 |
| 单进程 HTTP | tests/integration.py | JSON 请求及错误响应、UTF-8、分页、配置 CRUD、心跳恢复和过期、并发编辑 |
| 旧版数据库 | tests/migration.py | 持久实例、历史版本、删除标记、迁移幂等和失败回滚 |
| 三节点 | tests/cluster.py | 两个 alpha 节点与一个 beta 节点，跨进程续约与通知、冲突隔离、权限、宕机与重启 |
| 客户端切换 | tests/failover.py | 首节点离线时冷启动，运行中切换节点，条件清理不删除他人的版本 |

## 控制台逻辑

使用 Node.js 22 或更新版本，无需安装第三方依赖。

```sh
node --test tests/config-text.test.cjs tests/console-api.test.cjs
```

这组用例直接加载浏览器使用的请求与文本模块，验证 JSON 类型、认证过期、冲突提示、空响应、版本检查、换行保留和大文本降级。完整浏览器交互仍需按下方步骤单独验收。

## 用外部数据库复测

默认测试使用独立临时目录中的 SQLite。外部库必须是为测试专门新建的空库。测试会建表及写入真实数据，集群测试还会故意终止测试服务进程。不要指向业务库。测试结束后由测试环境回收专用数据库。

```sh
dotnet build Orbit.slnx -c Release
ORBIT_TEST_PROVIDER=PostgreSQL ORBIT_TEST_CONNECTION_STRING="${TEST_PG_DSN:?}" python3 tests/cluster.py
ORBIT_TEST_PROVIDER=MySQL ORBIT_TEST_CONNECTION_STRING="${TEST_MYSQL_DSN:?}" python3 tests/cluster.py
```

测试会核对实际驱动名称。外部库至少需要应用账户可以在测试库中建表、创建索引、读写，并在 MySQL 上使用命名锁。建议在 CI 中分别创建临时 PostgreSQL 17、MySQL 8.4，避免共享状态干扰。

## 控制台人工验收

1. 以 admin 登录，新增命名空间，在服务发现注册同一服务的两个实例，使用不同的可用区和端口。
2. 禁用其中一个，确认概览中的健康数和可用数分别统计。对照 `availableOnly=true` 的返回值。
3. 发布两版配置，比较逐行差异并恢复第一版。确认恢复生成新版本，审计显示本次发布。
4. 在双集群部署中从 alpha 切换到 beta。检查来自 alpha 的实例和配置不会在 beta 展示。
5. 使用 reader 登录确认无编辑按钮，并验证直接写入请求返回 403。

6. 同时打开两份实例编辑表单，先保存一份，再提交另一份。第二次应为 409，确认最新设置未被覆盖。对已打开的注销确认框做相同验证。
7. 通过 API 发布包含 CRLF 的配置，网页不改动直接保存。检查正文和版本都未变化，再编辑一行并核对换行风格。
8. 两个页面选中同一空命名空间，在一端删除，另一端刷新后应切回 public。确认不是展示原空间的旧数据。

## 0.3.0 本地验收记录

| 验证范围 | 通过数量 |
| --- | ---: |
| xUnit 单元测试 | 90 |
| Node 控制台单元测试 | 16 |
| 解决方案及分层约束 | 5 |
| 独立 HTTP、SQLite 迁移、客户端进程 | 9 + 2 + 2 |
| SQLite、PostgreSQL 17、MySQL 8.4 三节点场景 | 每种数据库 7 项 |

同一组三节点场景在三个驱动上重复执行。Docker 引擎启动、生产压测和真实数据库主备切换单独验收，不能从上述通过数量推断。
