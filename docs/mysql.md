# 用 MySQL 运行 Orbit

**简体中文** · [English](mysql.en.md)

[选择数据库](databases.md) · [部署](deployment.md) · [服务端参数](settings.md) · [备份与恢复](recovery.md)

多个 Orbit 节点可以共用一个 MySQL 数据库。Orbit 在 MySQL 8.0 和 8.4 上测试过，通过 MySqlConnector 连接。没有测试过 MariaDB 和 5.7。

## 准备数据库

以管理员身份连接，创建专用的数据库和账号。把密码换成自己生成的随机值，可以用 `openssl rand -hex 32` 生成。

```sql
CREATE DATABASE orbit CHARACTER SET utf8mb4 COLLATE utf8mb4_bin;
CREATE USER 'orbit'@'%' IDENTIFIED BY 'change-me' REQUIRE SSL;
GRANT SELECT, INSERT, UPDATE, DELETE, CREATE, ALTER, INDEX ON orbit.* TO 'orbit'@'%';
```

Orbit 启动时自动建表，以上权限已经够用，不需要授予其他库的权限。可以把 `%` 换成 Orbit 所在的网段，进一步限制来源。

## 连接字符串

```text
Server=db.example.internal;Port=3306;Database=orbit;User ID=orbit;Password=...;SSL Mode=VerifyFull;SSL CA=/etc/orbit/ca.pem;Maximum Pool Size=30
```

| 字段 | 说明 |
| --- | --- |
| `SSL Mode` | 远程连接使用 `VerifyFull`，同时校验证书和主机名。`Required` 只加密，不校验对方身份 |
| `SSL CA` | 签发数据库证书的 CA。使用公共 CA 时可以省略 |
| `Maximum Pool Size` | 每个节点最多打开的连接数，默认 100。MySQL 默认总共接受 151 个，多节点时必须调低 |

MySQL 自动生成的证书不包含主机名，只能用 `VerifyCA` 校验。生产环境请换成与主机名匹配的证书。

## 启动和验证

使用容器时，按 [Docker 使用外部数据库](deployment.md#docker-使用外部数据库)操作。下面从源码启动。通过环境变量传入连接字符串和管理员密码，不要写在命令行或代码仓库里。

```bash
export Orbit__Provider=MySQL
export Orbit__ConnectionString="${ORBIT_DATABASE:?请提供数据库连接字符串}"
export Orbit__AdminToken="${ORBIT_ADMIN_TOKEN:?请提供管理员密码}"
export Orbit__ClusterId=shop Orbit__NodeId=shop-1
export ASPNETCORE_URLS=http://127.0.0.1:8848
dotnet run --project src/Orbit -c Release
```

在另一个终端确认连接的数据库和节点：

```bash
base=http://127.0.0.1:8848
curl -fsS "$base/health"
curl -fsS -H "Authorization: Bearer $ORBIT_ADMIN_TOKEN" "$base/api/v1/overview?compact=true" |
  python3 -c 'import json,sys; o=json.load(sys.stdin); print(o["provider"], o["clusterId"], [n["nodeId"] for n in o["nodes"]])'
```

第二条应输出 `MySQL shop ['shop-1']`。再启动一个节点时，保持数据库、集群 ID 和管理员密码不变，把节点名改为 `shop-2`，端口改为 `8849`。生产环境的安装方式见[部署](deployment.md)。

## 存储行为

| 关注点 | 说明 |
| --- | --- |
| 建表和升级 | 多个节点同时启动时，用命名锁保证只有一个节点建表。MySQL 的建表语句会立即提交，中途失败后重新启动会补齐剩下的表 |
| 表的格式 | 使用 InnoDB 和 `utf8mb4_bin`，与数据库的默认设置无关。服务名和配置键区分大小写 |
| 并发写入 | 使用读已提交和行锁。同一命名空间的配置写入依次执行，同时到达的[合并成一个事务](architecture.md#合并请求的规则)。不同空间互不影响 |
| 读取 | 使用可重复读，一次请求中的多条查询看到同一份数据 |
| 死锁 | 读取自动重试。写入会回滚并返回 503，心跳由 SDK 重试，发布等操作需要重新提交 |
| 数据库重启或切换 | 几秒内自动重新连接。中断期间[从内存副本读取配置](operations.md#数据库中断时继续读取配置) |

## 高可用

Orbit 连接的必须是可写的主库，不使用只读副本。主备切换由 InnoDB Cluster、云数据库等方案完成，切换期间 Orbit 会等待并自动重连。

异步复制可能在切换时丢失最后几次写入，包括刚发布的配置。不能接受时使用半同步复制或组复制。

推荐用三台 MySQL 组成 InnoDB Cluster，并在每个 Orbit 节点旁边运行 MySQL Router，配置见 [MySQL 主备切换](operations.md#mysql-主备切换)。使用云数据库自带的切换时，上线前请演练一次，确认节点恢复就绪并能读写。节点与主库应放在同一地区，[距离越远越慢](operations.md#orbit-节点与数据库的距离)。

不支持多主同时写入。使用组复制时选择单主模式。

## 日常维护

- **备份。** 使用 `mysqldump --single-transaction` 或平台的时间点恢复。另外导出 [Orbit 快照](recovery.md)，可以恢复到其他种类的数据库。
- **监控。** 关注连接数、锁等待，以及 Orbit 的 `orbit_connection_seconds` 和 `orbit_database_seconds`。
- **时间。** 租约使用数据库服务器的时间。服务器时间大幅跳变会让实例提前或延后过期，请保持时间同步。

## 常见问题

| 现象 | 处理 |
| --- | --- |
| `Access denied for user` | 用户名、密码或来源地址不匹配，也可能是账号要求 TLS 而连接没有加密。Orbit 会直接退出，修正后重新启动 |
| `Access denied ... to database` | 数据库不存在，或没有执行上面的 `GRANT`。Orbit 不会自动创建数据库 |
| `Too many connections` | 连接数超过上限。[调低每个节点的连接池](operations.md#设置数据库连接池) |
| `SSL Authentication Error` 或证书校验失败 | 核对 `SSL CA` 指向的证书，以及 `Server` 与证书中的主机名是否一致 |
| 反复提示暂时无法连接数据库 | 检查地址、端口和防火墙。约一分钟后仍连不上会退出 |

## 验收测试

使用其他版本或托管服务时，先在**专用的空数据库**上运行仓库的多节点测试。测试会留下数据，不要指向正在使用的数据库。

```bash
dotnet build src/Orbit -c Release
(
  set -e
  export ORBIT_TEST_PROVIDER=MySQL
  export ORBIT_TEST_CONNECTION_STRING="${ORBIT_TEST_DATABASE:?请提供专用测试库的连接字符串}"
  for suite in cluster releases services outage
  do
    python3 -B "tests/$suite.py"
  done
)
```

全部测试的说明见[测试与验收](testing.md#postgresql-与-mysql)。
