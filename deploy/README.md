# 在本机运行两个 Orbit 集群

**简体中文** · [English](README.en.md)

本例用 Docker Compose 启动三个 Orbit 节点和一个 PostgreSQL 17 实例。两个集群共用数据库，按集群 ID 隔离注册信息和配置。数据库只有一个实例，停止它会同时影响两个集群。

| 集群 | 节点 | 宿主机上的控制台 |
| --- | --- | --- |
| alpha | alpha-1 | <http://127.0.0.1:8848> |
| alpha | alpha-2 | <http://127.0.0.1:8849> |
| beta | beta-1 | <http://127.0.0.1:8850> |

## 首次启动

准备支持 Linux 容器的 Docker、带 `--wait` 选项的 Docker Compose、OpenSSL 和 curl。在仓库根目录打开终端，执行下面的命令。它会按 `.env.example` 的格式创建 `.env`，为每一项单独生成 32 字节随机值。已有文件不会被覆盖。

```sh
cd deploy
(
  set -euC
  umask 077
  {
    for name in POSTGRES_PASSWORD ORBIT_DB_PASSWORD ORBIT_ADMIN_TOKEN
    do
      value=$(openssl rand -hex 32)
      printf '%s=%s\n' "$name" "$value"
    done
  } > .env
)
```

`POSTGRES_PASSWORD` 仅用于 PostgreSQL 管理员，Orbit 使用应用账号 `orbit` 和 `ORBIT_DB_PASSWORD`。数据库密码使用十六进制，避免连接字符串中的分隔符。三个节点共用 `ORBIT_ADMIN_TOKEN`，长度至少 24 个字符。请限制 `.env` 仅本人可读写，避免上传该文件或分享展开后的 Compose 配置。若终端已导出同名变量，请先清除，以免覆盖文件中的值。

继续在 `deploy` 目录运行以下命令。

```sh
chmod 600 .env
docker compose config -q
docker compose up -d --build --wait
docker compose ps
for port in 8848 8849 8850
do
  curl -fsS "http://127.0.0.1:$port/health"
  printf '\n'
done
```

首次启动时，PostgreSQL 通过 `init.sql` 创建应用角色并授予建表权限。数据库就绪后，`alpha-1` 先初始化表结构，通过健康检查后其余两个节点再启动。每个节点最多使用 30 个数据库连接，增加节点前请[重新分配连接数](../docs/operations.md#设置数据库连接池)。

用账号 `admin` 和 `.env` 中的 `ORBIT_ADMIN_TOKEN` 登录。在 8848 的默认命名空间发布一条测试配置，再打开 8849 和 8850。8849 应能读到这条配置，8850 应保持独立。验证后可在任一 alpha 节点删除测试配置。

## 访问范围和持久化

容器内的 HTTP 服务监听 `0.0.0.0:8848`，并开启 `Orbit__AllowRemote` 以接收容器网络中的请求。宿主机只在 `127.0.0.1` 发布三个端口，数据库端口不映射到宿主机。`Orbit__AdvertisedAddress` 使用表中的宿主机地址，显示在控制台中。`Orbit__PeerAddress` 使用容器网络中的名称，供同一集群的节点互相访问。请保留本机绑定，避免在公网用明文 HTTP 传输密码。

镜像使用 .NET 的非特权用户 `APP_UID` 运行。PostgreSQL 数据保存在 `postgres-data` 卷，两个 alpha 节点共享 `alpha-keys` 卷，beta 使用独立的 `beta-keys` 卷。这些密钥用于保护登录凭据，请限制卷和备份的访问权限。

如果改用宿主机目录挂载密钥，先用下列命令查询镜像中的用户 ID。将每个密钥目录的所有者设为该 ID，权限设为 `0700`，并确认容器用户能读写。另请确保 PostgreSQL 容器用户能读取挂载的 `init.sql`。

```sh
docker compose run --rm --no-deps --entrypoint id alpha-1 -u
```

在 `deploy` 目录用 `docker compose logs --tail 100` 排查启动问题。执行 `docker compose down` 可停止服务并保留命名卷，再用 `docker compose up -d --wait` 启动。请保存原有 `.env`。初始化脚本只在创建空数据库时执行，修改 `.env` 不会自动修改已有数据库的密码。轮换数据库密码时需同步更新数据库角色和配置，并重建容器。

## 改用现有 MySQL 8.4

先在容器网络可达的 MySQL 8.4 实例中创建 `utf8mb4` 编码的 `orbit` 数据库，给专用账号授予该库的建表、索引和读写权限。在 `.env` 中另设 `ORBIT_MYSQL_PASSWORD`，填入该账号的十六进制密码。将 `compose.yaml` 的 `x-orbit-environment` 中对应两项改为以下内容，其余环境变量保持原样。

```yaml
Orbit__Provider: MySQL
Orbit__ConnectionString: "Server=mysql.internal.example;Port=3306;Database=orbit;User ID=orbit;Password=${ORBIT_MYSQL_PASSWORD:?Set ORBIT_MYSQL_PASSWORD in .env};SSL Mode=VerifyFull;Maximum Pool Size=30"
```

将示例主机名换成与服务器证书匹配的实际地址，确保容器信任其签发机构。移除 `postgres` 服务和 `alpha-1` 对它的 `depends_on`，确认 MySQL 已就绪后重新启动。此操作只切换连接，不迁移 PostgreSQL 中的已有数据。
