# 选择数据库

**简体中文** · [English](databases.en.md)

[SQLite](sqlite.md) · [PostgreSQL](postgresql.md) · [MySQL](mysql.md) · [SQL Server](sqlserver.md) · [服务端参数](settings.md#存储与运行模式)

Orbit 支持四种数据库，功能相同，用 `Orbit__Provider` 选择。只有一台服务器时用默认的 SQLite，需要多个节点时用团队已经在运维的那一种。

| | SQLite | PostgreSQL | MySQL | SQL Server |
| --- | --- | --- | --- | --- |
| 需要单独安装 | 不需要 | 需要 | 需要 | 需要 |
| 多台机器部署 | 不支持 | 支持 | 支持 | 支持 |
| 数据库中断时读取配置、注册和发现服务 | 不适用，数据库在本机 | [支持](operations.md#数据库中断时继续工作) | 支持 | 支持 |
| 测试过的版本 | 随程序附带 | 16、17 | 8.0、8.4 | 2022 |
| 压测中运行正常的规模 | 10000 个实例 | 10000 个实例 | 10000 个实例 | 10000 个实例 |
| 该规模下更新通知的 p95 | 0.3 秒 | 0.3 秒 | 0.8 秒 | 0.8 秒 |
| 自动切换主备 | 不适用 | [已验证 Patroni 方案](operations.md#数据库主备自动切换) | [已验证 InnoDB Cluster 方案](operations.md#mysql-主备切换) | [已验证 Pacemaker 方案](operations.md#sql-server-主备切换)，没有验证 Windows 故障转移群集 |
| 使用前的准备 | 指定数据目录 | [创建数据库和账号](postgresql.md#准备数据库) | [创建数据库和账号](mysql.md#准备数据库) | [创建数据库，开启快照隔离](sqlserver.md#准备数据库) |

压测的压力端、Orbit 和数据库在同一台 4 核机器上，分开部署时的结果会更好，详见[性能记录](performance.md#千级实例压测)。其他版本没有测试过，使用前请先运行各页面最后的验收测试。

没有特别偏好时，建议选择 PostgreSQL。三种外部数据库中，它在 10000 个实例时推送最快，自动切换也只需要两台数据库。

## 共同要求

- **使用独立的数据库。** 不要和业务表放在一起，避免误操作和资源争用。
- **提前创建好数据库和账号。** Orbit 会自动建表和升级，但不会创建数据库本身。账号需要建表、建索引和读写权限。
- **限制连接数。** 所有节点的连接池合计要低于数据库的上限，见[设置数据库连接池](operations.md#设置数据库连接池)。
- **使用加密连接。** 数据库不在本机时，在连接字符串中启用 TLS 并校验证书。
- **安排高可用。** 节点之间通过数据库协作，数据库停止后，节点用内存维持读取配置、注册和服务发现，默认最长 30 分钟，其他操作都不可用。增加 Orbit 节点不能避免这种中断。
- **节点靠近数据库。** 节点与主库应在同一地区，[距离越远越慢](operations.md#orbit-节点与数据库的距离)。
- **不要手工改表。** 需要修改数据时使用控制台或 API，它们会同时写入审计和历史。

## 数据量

数据会自动清理，日常不需要维护。

| 数据 | 保留多久 |
| --- | --- |
| 临时实例、节点和订阅记录 | 停止续约后自动移除。离线节点的记录保留到[手动退役](operations.md#退役和调整租约) |
| 配置历史 | 每个键最近 30 次 |
| 操作审计 | 30 天 |
| 发布申请 | 一直保留，需要定期关注表的大小 |

实例、节点和订阅会频繁更新，但行数不多。磁盘占用主要取决于配置正文的大小和历史次数。

## 多个集群共用一个数据库

不同的 `Orbit__ClusterId` 会隔离数据，可以共用一个数据库。它们也会共享数据库的故障和性能，所以生产环境建议使用独立的数据库。

## 更换数据库

修改 `Orbit__Provider` 或连接字符串只会切换目标，不会带走原来的数据。需要迁移时，用[快照](recovery.md)导出再导入，四种数据库之间可以任意迁移。下面从 SQLite 迁移到 PostgreSQL。

1. 准备一个全新的空数据库，不要先启动 Orbit。
2. 导出原来的数据。节点可以继续运行，但导出之后的修改不会进入快照，所以正式迁移前要停止发布。

   ```bash
   export Orbit__Recovery__Key="$(openssl rand -base64 32)"
   export Orbit__Recovery__Path="$PWD/move/latest.orbit"
   export Orbit__ClusterId=default
   Orbit__Recovery__Action=backup Orbit__DataDirectory="$PWD/src/Orbit/data" \
     dotnet src/Orbit/bin/Release/net10.0/Orbit.dll
   ```

3. 停止原来的节点，再导入新数据库并启用它。

   ```bash
   export Orbit__Provider=PostgreSQL Orbit__Mode=Cluster
   export Orbit__ConnectionString="${ORBIT_DATABASE:?请提供新数据库的连接字符串}"
   Orbit__Recovery__Action=restore dotnet src/Orbit/bin/Release/net10.0/Orbit.dll
   Orbit__Recovery__Action=promote dotnet src/Orbit/bin/Release/net10.0/Orbit.dll
   ```

4. 用新数据库启动节点，核对配置、历史和持久实例，再把应用指向新节点。

快照不包含临时实例，应用连接新节点后会自动重新注册。原来启用了配置加密时，新节点要使用相同的 `Orbit__ConfigKeys`。`promote` 默认要求快照在 5 分钟内生成，超过时重新导出。数据很多时导入本身就要几分钟，请按[实测时间](performance.md#大数据量)调大 `Orbit__Recovery__MaxAgeSeconds`。
