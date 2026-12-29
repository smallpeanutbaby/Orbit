# 测试与验收

从仓库根目录执行，环境为 .NET 10 SDK 和 Python 3.10 以上版本。单元测试与 Python 集成测试可分开运行。

```sh
dotnet test tests/Orbit.UnitTests -c Release
python3 tests/verify.py
```

第二条命令检查依赖锁、编译 Release、执行 xUnit、检查分层，然后运行以下集成测试。任何命令失败都会停止。Windows 可用 `py -3` 代替 `python3`。进程中断测试依赖 POSIX 信号，在 Windows 上自动跳过。

| 范围 | 入口 | 核心断言 |
| --- | --- | --- |
| 单元测试 | tests/Orbit.UnitTests | 实例健康边界、权重、版本校验、摘要监听、节点会话、命名空间、客户端重试与取消 |
| 工程约束 | tests/architecture.py | 项目引用方向、解决方案完整性、框架和数据库引用 |
| 单进程 HTTP | tests/integration.py | 真实表单、UTF-8、分页、配置 CRUD、心跳恢复和过期、并发编辑 |
| 旧版数据库 | tests/migration.py | 持久实例、历史版本、删除标记、迁移幂等和失败回滚 |
| 三节点 | tests/cluster.py | 两个 alpha 节点与一个 beta 节点，跨进程续约与通知、冲突隔离、权限、宕机与重启 |
| 客户端切换 | tests/failover.py | 真正的 DemoClient 在首节点终止后从另一节点继续续约并完成清理 |

## 用外部数据库复测

默认测试使用独立临时目录中的 SQLite。外部库必须是为测试专门新建的空库。测试会建表及写入真实数据，集群测试还会故意终止测试服务进程。不要指向业务库。测试结束后由测试环境回收专用数据库。

```sh
dotnet build Orbit.slnx -c Release
ORBIT_TEST_PROVIDER=PostgreSQL ORBIT_TEST_CONNECTION_STRING="${TEST_PG_DSN:?}" python3 tests/cluster.py
ORBIT_TEST_PROVIDER=MySQL ORBIT_TEST_CONNECTION_STRING="${TEST_MYSQL_DSN:?}" python3 tests/cluster.py
```

测试会核对实际驱动名称。外部库至少需要应用账户可以在测试库中建表、创建索引、读写，并在 MySQL 上使用命名锁。建议在 CI 中分别创建临时 PostgreSQL 17、MySQL 8.4，避免共享状态干扰。

## 控制台人工验收

1. 以 admin 登录，新增命名空间，在服务发现注册同一服务的两个实例，使用不同的服务集群和端口。
2. 禁用其中一个，确认概览中的健康数和可用数分别统计。对照 `healthyOnly=true` 的返回值。
3. 发布两版配置，比较逐行差异并恢复第一版。确认恢复生成新版本，审计显示本次发布。
4. 在双集群部署中从 alpha 切换到 beta。检查来自 alpha 的实例和配置不会在 beta 展示。
5. 使用 reader 登录确认无编辑按钮，并验证直接写入请求返回 403。
