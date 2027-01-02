# 用 PostgreSQL 运行 Orbit

**简体中文** · [English](postgresql.en.md)

[选择数据库](databases.md) · [部署](deployment.md) · [服务端参数](settings.md) · [备份与恢复](recovery.md)

多个 Orbit 节点可以共用一个 PostgreSQL 数据库。Orbit 在 PostgreSQL 16 和 17 上测试过，通过 Npgsql 连接，不需要安装扩展。

## 准备数据库

以管理员身份用 `psql` 连接，创建专用的账号和数据库。把密码换成自己生成的随机值，可以用 `openssl rand -hex 32` 生成。

```sql
CREATE ROLE orbit LOGIN PASSWORD 'change-me';
CREATE DATABASE orbit;
REVOKE CONNECT ON DATABASE orbit FROM PUBLIC;
GRANT CONNECT ON DATABASE orbit TO orbit;
\connect orbit
GRANT USAGE, CREATE ON SCHEMA public TO orbit;
```

Orbit 启动时自动建表，所以账号需要在 `public` 中创建对象的权限。它不需要超级用户，也不需要创建数据库的权限。所有节点使用同一个账号，表的所有者才会一致。

## 连接字符串

```text
Host=db.example.internal;Port=5432;Database=orbit;Username=orbit;Password=...;SSL Mode=VerifyFull;Root Certificate=/etc/orbit/ca.crt;Maximum Pool Size=30
```

| 字段 | 说明 |
| --- | --- |
| `SSL Mode` | 远程连接使用 `VerifyFull`，同时校验证书和主机名。`Require` 只加密，不校验对方身份 |
| `Root Certificate` | 签发数据库证书的 CA。使用公共 CA 时可以省略 |
| `Maximum Pool Size` | 每个节点最多打开的连接数，默认 100。PostgreSQL 默认总共只接受 100 个，多节点时必须调低 |
| `Timeout` | 建立连接的超时时间，默认 15 秒。使用主备切换时建议设为 3 秒，尽快放弃没有响应的服务器 |

## 启动和验证

使用容器时，按 [Docker 使用外部数据库](deployment.md#docker-使用外部数据库)操作。下面从源码启动。通过环境变量传入连接字符串和管理员密码，不要写在命令行或代码仓库里。

```bash
export Orbit__Provider=PostgreSQL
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

第二条应输出 `PostgreSQL shop ['shop-1']`。再启动一个节点时，保持数据库、集群 ID 和管理员密码不变，把节点名改为 `shop-2`，端口改为 `8849`。生产环境的安装方式见[部署](deployment.md)。

## 存储行为

| 关注点 | 说明 |
| --- | --- |
| 建表和升级 | 多个节点同时启动时，用事务级 advisory lock 保证只有一个节点建表。中途失败会整体回滚 |
| 并发写入 | 使用读已提交和行锁。同一命名空间的配置写入依次执行，同时到达的[合并成一个事务](architecture.md#合并请求的规则)。不同空间互不影响 |
| 读取 | 使用可重复读，一次请求中的多条查询看到同一份数据 |
| Kerberos 加密 | 默认关闭，避免 DNS 不可用时每条新连接多等十几秒。需要时在连接字符串中设置 `GSS Encryption Mode` |
| 大小写 | 服务名和配置键区分大小写 |
| 死锁 | 读取自动重试。写入会回滚并返回 503，心跳由 SDK 重试，发布等操作需要重新提交 |
| 数据库重启或切换 | 几秒内自动重新连接。中断期间[从内存副本读取配置](operations.md#数据库中断时继续读取配置) |

## 高可用

Orbit 连接的必须是可写的主库，不使用只读副本。推荐用 Patroni 管理主备，并在每个 Orbit 节点旁边运行 HAProxy，配置见[数据库主备自动切换](operations.md#数据库主备自动切换)。这套方案在 PostgreSQL 16 上[实测](performance.md#断电与断网实测)过，主库断电后约 23 秒恢复写入，已经确认的发布没有丢失。

- **使用同步复制。** 异步复制可能在切换时丢失最后几次写入，包括刚发布的配置。
- **不要只在连接字符串中填写多台主机。** 旧主库没有响应时，驱动会反复尝试连接它，造成停顿。
- **节点与主库放在同一地区。** 一次心跳要与数据库往返 2 次，[距离越远越慢](operations.md#orbit-节点与数据库的距离)。

使用云数据库自带的切换时，上线前请演练一次，确认节点恢复就绪并能读写。没有测试过 PgBouncer 的事务级连接池。节点自带连接池，通常不需要再加一层。

## 日常维护

- **备份。** 使用 `pg_dump` 或平台的时间点恢复。另外导出 [Orbit 快照](recovery.md)，可以恢复到其他种类的数据库。
- **清理。** 实例和节点的续约会频繁更新少量的行，保持 `autovacuum` 开启即可。
- **监控。** 关注连接数、锁等待，以及 Orbit 的 `orbit_connection_seconds` 和 `orbit_database_seconds`。

## 常见问题

| 现象 | 处理 |
| --- | --- |
| `28P01: password authentication failed` | 用户名或密码不正确。Orbit 会直接退出，修正后重新启动 |
| `3D000: database "orbit" does not exist` | 先创建数据库，Orbit 不会自动创建 |
| `42501: permission denied for schema public` | 没有执行上面的 `GRANT ... ON SCHEMA public`，或执行时连接的是其他数据库 |
| `Exception while performing SSL handshake` | 核对 `Root Certificate` 指向的证书，以及 `Host` 与证书中的主机名是否一致 |
| `53300: sorry, too many clients already` | 连接数超过上限。[调低每个节点的连接池](operations.md#设置数据库连接池) |
| 反复提示暂时无法连接数据库 | 检查地址、端口、防火墙和 `pg_hba.conf`。约一分钟后仍连不上会退出 |

## 验收测试

使用其他版本或托管服务时，先在**专用的空数据库**上运行仓库的多节点测试。测试会留下数据，不要指向正在使用的数据库。

```bash
dotnet build src/Orbit -c Release
(
  set -e
  export ORBIT_TEST_PROVIDER=PostgreSQL
  export ORBIT_TEST_CONNECTION_STRING="${ORBIT_TEST_DATABASE:?请提供专用测试库的连接字符串}"
  for suite in cluster releases services outage
  do
    python3 -B "tests/$suite.py"
  done
)
```

全部测试的说明见[测试与验收](testing.md#postgresql-与-mysql)。
