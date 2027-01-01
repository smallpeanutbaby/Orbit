# 用 SQL Server 运行 Orbit

**简体中文** · [English](sqlserver.en.md)

[选择数据库](databases.md) · [部署](deployment.md) · [服务端参数](settings.md) · [备份与恢复](recovery.md) · [测试手册](testing.md)

Orbit 通过 Dapper 和 `Microsoft.Data.SqlClient` 连接 SQL Server。选择 `Orbit__Provider=SqlServer`，也可使用别名 `mssql`。单个 Orbit 进程只连接一个数据库，多个节点可共享同一可写库。

## 准备数据库

1. 预建独立数据库，例如 `orbit`。节点启动时会创建业务表、索引并登记版本，连接账号需要相应权限和业务表读写权限。所有节点应使用相同默认架构，通常为 `dbo`。
2. 使用支持 [DATEDIFF_BIG](https://learn.microsoft.com/sql/t-sql/functions/datediff-big-transact-sql) 的 SQL Server 2016 或更新引擎。上线前请在计划使用的版本、兼容级别、身份和网络环境中执行下面的验收。
3. 在目标数据库中开启快照隔离。Orbit 用它读取数据，读取和写入不会互相等待。没有开启时 Orbit 仍能运行，但并发写入较多时会出现死锁和明显的延迟，启动日志中也会提示。已经在运行的节点需要重启后才会使用。Azure SQL 默认已开启。

   ```sql
   ALTER DATABASE CURRENT SET ALLOW_SNAPSHOT_ISOLATION ON;
   ```

4. 确认节点可以连接目标数据库并验证证书。使用 Windows 集成身份时，连接串格式可参考下例。替换主机名、端口和数据库名。若使用 SQL 登录，请由部署平台注入含凭据的完整连接串，避免提交到代码库。

```text
Server=tcp:db.example.internal,1433;Database=orbit;Integrated Security=true;Encrypt=true;TrustServerCertificate=false
```

远程连接需要服务端证书与连接地址匹配，节点应信任签发链。详见 [SqlClient 的证书校验说明](https://learn.microsoft.com/sql/connect/ado-net/encryption-and-certificate-validation)。本机 LocalDB 测试脚本的证书设置仅用于该脚本创建的临时实例。

## 启动和验收

使用容器时，按 [Docker 使用外部数据库](deployment.md#docker-使用外部数据库)操作。以下 PowerShell 示例从仓库根目录运行。由部署平台预先设置 `ORBIT_SQLSERVER_DSN` 与 `ORBIT_ADMIN_TOKEN`，命令只绑定本机回环地址。

```powershell
if (-not $env:ORBIT_SQLSERVER_DSN -or -not $env:ORBIT_ADMIN_TOKEN) {
    throw '请先注入专用数据库连接字符串和管理员密码'
}
$env:Orbit__Provider = 'SqlServer'
$env:Orbit__ConnectionString = $env:ORBIT_SQLSERVER_DSN
$env:Orbit__Mode = 'Cluster'
$env:Orbit__ClusterId = 'shop'
$env:Orbit__NodeId = 'shop-1'
$env:Orbit__AdminToken = $env:ORBIT_ADMIN_TOKEN
$env:ASPNETCORE_URLS = 'http://127.0.0.1:8848'
dotnet restore Orbit.slnx --locked-mode
if ($LASTEXITCODE -ne 0) { throw '依赖还原失败' }
dotnet run --project src/Orbit --no-restore -c Release
```

在同样已注入管理员密码的第二个终端中检查实际连接的提供程序和目标集群。健康检查返回 `UP`，概览应显示 `SqlServer`、`shop`、`shop-1`。

```powershell
$base = 'http://127.0.0.1:8848'
Invoke-RestMethod "$base/health"
$headers = @{ Authorization = "Bearer $env:ORBIT_ADMIN_TOKEN" }
Invoke-RestMethod "$base/api/v1/overview?compact=true" -Headers $headers |
    Select-Object provider, clusterId, nodeId, version
```

同机再启一个节点时，复用连接串和集群标识，将节点名与监听端口分别改为 `shop-2` 和 `8849`。在第一个节点发布测试配置，在第二个节点读取并检查修订号。启用控制台登录、审批、正文加密或仲裁时，需要按[部署设置](settings.md)统一节点策略和密钥。

## 存储行为

| 关注点 | 实现及验收要点 |
| --- | --- |
| 启动并发 | [迁移器](../src/Orbit.Infrastructure/Schema/Migrator.cs)在事务内通过 `sp_getapplock` 串行化表和索引创建。发生迁移锁超时时检查其他启动进程和数据库锁等待 |
| 标识与编码 | [SQL 方言](../src/Orbit.Infrastructure/Database/SqlDialect.cs)使用 Unicode 文本列及 `Latin1_General_100_BIN2` 排序规则。分组、服务和配置键区分大小写 |
| 跨节点写入 | 通过 `UPDLOCK` 保护关键行，业务变更和审计共用事务。同一命名空间的写入依次执行，不同命名空间[互不等待](performance.md#sql-server-多个命名空间同时写入)。在压力测试中关注热点空间的等待时间 |
| 读取 | 使用[快照隔离](https://learn.microsoft.com/sql/connect/ado-net/sql/snapshot-isolation-sql-server)，会占用一部分 tempdb 空间。没有开启时改用可串行化事务，遇到死锁自动重试 |
| 数据库重启或中断 | Orbit 默认关闭连接池的失败等待，恢复后立即重新连接。需要保留驱动的默认行为时，在连接串中指定 `Pool Blocking Period=AlwaysBlock` |
| 容量 | 单台 4 核机器上，10000 个实例以内运行正常，更新通知比 PostgreSQL 慢，见[压测结果](performance.md#千级实例压测) |
| 备库恢复 | [备库导入](../src/Orbit.Infrastructure/Recovery/StandbyDatabase.cs)用 `IDENTITY_INSERT` 保留修订、审批和审计编号。恢复身份需要拥有相应表或具备 [ALTER 权限](https://learn.microsoft.com/sql/t-sql/statements/set-identity-insert-transact-sql) |
| 跨库存量迁移 | 更换连接串只会切换目标。迁入已有数据时，按[恢复手册](recovery.md)把加密快照导入全新的独占目标库，核对状态并隔离旧主后再提升 |

Orbit 的节点冗余依赖共享数据库可用。已经用 Pacemaker 和同步提交的 Always On 副本验证过自动切换，要求见 [SQL Server 主备切换](operations.md#sql-server-主备切换)。Windows 故障转移群集没有验证，上线前请演练备份、切换和恢复。

## 在 Windows 上复现 CI

需要 PowerShell 7、.NET 10 SDK、Python 3.10+、[SQL Server Express LocalDB](https://learn.microsoft.com/sql/connect/ado-net/sql/sqlclient-support-localdb) 和 ODBC 版 `sqlcmd`。从仓库根目录运行。

```powershell
dotnet restore src/Orbit/Orbit.csproj --locked-mode
if ($LASTEXITCODE -ne 0) { throw '依赖还原失败' }
dotnet build src/Orbit/Orbit.csproj -c Release --no-restore
if ($LASTEXITCODE -ne 0) { throw '构建失败' }
./tests/sqlserver.ps1
```

[验证脚本](../tests/sqlserver.ps1)创建随机命名的本机实例与空库，先将临时 SQLite 数据迁入，重复恢复同一快照并提升。然后检查中文配置、历史、删除标记、审批、持久实例、应用关系、配置配额和新增记录编号。随后依次运行集群、账号、审批、运维、配额、应用和订阅测试。任一套件失败会终止作业，退出时清理本次创建的数据库和实例。

## 在独立测试服务器验证

常规多节点测试会留下测试数据。下面的 Bash 示例仅面向已为本次测试准备的独立数据库。先构建 Release 宿主，再注入测试库连接字符串。

```bash
(
  set -e
  export ORBIT_TEST_PROVIDER=SqlServer
  export ORBIT_TEST_CONNECTION_STRING="${ORBIT_SQLSERVER_TEST_DSN:?请提供专用测试库连接字符串}"
  for suite in cluster identity releases operations quota applications streams
  do
    python3 -B "tests/$suite.py"
  done
)
```

单独运行[迁移用例](../tests/portable.py)时需要另一份**全新、独占的空数据库**。此操作会将目标库登记为备库并提升，不能传入常规测试库、共享开发库或生产库。未设置专用空库变量时，迁移用例默认跳过。

```bash
(
  unset ORBIT_TEST_PROVIDER ORBIT_TEST_CONNECTION_STRING ORBIT_TEST_FRESH_POSTGRES ORBIT_TEST_FRESH_MYSQL
  ORBIT_TEST_FRESH_SQLSERVER="${ORBIT_EMPTY_SQLSERVER_DSN:?请提供独占的空库}" python3 -B tests/portable.py
)
```
