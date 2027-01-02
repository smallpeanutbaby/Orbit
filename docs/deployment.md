# 部署 Orbit

**简体中文** · [English](deployment.en.md)

[选择数据库](databases.md) · [服务端参数](settings.md) · [运行手册](operations.md) · [故障排查](troubleshooting.md)

Orbit 是一个进程，控制台包含在内，不需要单独部署前端。先选择部署方式，再按对应的步骤操作。

| 方式 | 适合 | 数据库 | 一个节点停机时 |
| --- | --- | --- | --- |
| [Docker 单机](#docker-单机) | 试用、开发和测试环境 | SQLite | 服务中断，应用沿用已有的配置和实例列表 |
| [Docker 使用外部数据库](#docker-使用外部数据库) | 单台服务器，希望使用团队已有的数据库 | PostgreSQL、MySQL 或 SQL Server | 服务中断，应用沿用已有的配置和实例列表 |
| [systemd](#systemd) | 不使用容器的 Linux 服务器 | SQLite 或外部数据库 | 取决于节点数量 |
| [Docker Compose 多节点](../deploy/README.md) | 在一台机器上体验多节点和多集群 | 随附的 PostgreSQL | 其他节点继续服务 |
| [Kubernetes](#kubernetes) | 已有 Kubernetes 集群的生产环境 | 外部数据库 | 其他节点继续服务，自动补充节点 |

生产环境建议至少两个节点，使用外部数据库，并配置[数据库主备自动切换](operations.md#数据库主备自动切换)。

## 准备镜像

容器部署可以使用现成的镜像，也可以从源码构建。镜像使用非特权用户运行，用户 ID 是 1654。

从 [Docker Hub](https://hub.docker.com/r/hzt07240038/orbit) 拉取，不需要登录，目前只提供 linux/amd64：

```bash
docker pull hzt07240038/orbit:0.0.6
docker tag hzt07240038/orbit:0.0.6 orbit
```

连不上 Docker Hub 时，从 [GitHub Releases](https://github.com/smallpeanutbaby/Orbit/releases) 下载同一个镜像再导入：

```bash
version=0.0.6
file="orbit-server-$version-linux-amd64.tar.gz"
url="https://github.com/smallpeanutbaby/Orbit/releases/download/v$version/$file"
curl -fL -O "$url" -O "$url.sha256"
sha256sum -c "$file.sha256"
docker load -i "$file"
docker tag "ghcr.io/smallpeanutbaby/orbit:$version" orbit
```

其他架构或需要修改源码时，自行构建：

```bash
git clone https://github.com/smallpeanutbaby/Orbit.git
cd Orbit
docker build -t orbit .
```

在多台机器或 Kubernetes 中使用时，把后文中的镜像名换成 `hzt07240038/orbit:0.0.6`，或者推送到自己的镜像仓库后换成对应的地址。

## Docker 单机

容器需要接收来自宿主机的请求，所以必须开启 `Orbit__AllowRemote`。这里同时用 `Orbit__AdminToken` 指定管理员密码。端口只绑定到本机，对外提供服务前先[配置 HTTPS](operations.md#通过-https-反向代理访问)。

```bash
umask 077
printf 'Orbit__AdminToken=%s\nOrbit__AllowRemote=true\n' "$(openssl rand -hex 32)" > orbit.env
docker run -d --name orbit --restart unless-stopped \
  -p 127.0.0.1:8848:8848 --env-file orbit.env \
  -v orbit-data:/var/lib/orbit orbit
curl -fsS --retry 20 --retry-all-errors --retry-delay 1 http://127.0.0.1:8848/health
```

返回 `"status":"UP"` 后，打开 <http://127.0.0.1:8848>，用账号 `admin` 和 `orbit.env` 中 `Orbit__AdminToken` 的值登录。使用 SQLite 时也可以不设置它，由 Orbit 生成密码，用 `docker logs orbit` 查看。数据保存在 `orbit-data` 卷中，删除容器后重新创建不会丢失。

这种方式使用 SQLite。需要 PostgreSQL、MySQL 或 SQL Server 时，按下一节设置。

## Docker 使用外部数据库

数据库由两个参数决定。`Orbit__Provider` 选择种类，`Orbit__ConnectionString` 填写连接字符串。两项都不写时使用 SQLite。

### 连接已有的数据库

先创建空的数据库和专用账号，步骤见 [PostgreSQL](postgresql.md#准备数据库)、[MySQL](mysql.md#准备数据库) 或 [SQL Server](sqlserver.md#准备数据库)。表由 Orbit 自动创建。

把下面的内容保存为 `orbit.env`，换成自己的地址和密码。每行的值不要加引号，Docker 会把引号当作内容。密码可以用 `openssl rand -hex 32` 生成，避免出现分号等特殊字符。

```text
Orbit__AllowRemote=true
Orbit__AdminToken=替换为至少 24 位的随机字符
Orbit__NodeId=orbit-1
Orbit__Provider=PostgreSQL
Orbit__ConnectionString=Host=host.docker.internal;Port=5432;Database=orbit;Username=orbit;Password=替换为数据库密码;Maximum Pool Size=30
```

使用 MySQL 时，把最后两行换成：

```text
Orbit__Provider=MySQL
Orbit__ConnectionString=Server=host.docker.internal;Port=3306;Database=orbit;User ID=orbit;Password=替换为数据库密码;SSL Mode=Required;Maximum Pool Size=30
```

使用 SQL Server 时换成下面两行。`TrustServerCertificate=true` 不校验证书，只适合本机的数据库。

```text
Orbit__Provider=SqlServer
Orbit__ConnectionString=Server=host.docker.internal,1433;Database=orbit;User ID=orbit;Password=替换为数据库密码;Encrypt=true;TrustServerCertificate=true;Max Pool Size=30
```

然后启动：

```bash
chmod 600 orbit.env
docker run -d --name orbit --restart unless-stopped \
  --add-host host.docker.internal:host-gateway \
  -p 127.0.0.1:8848:8848 --env-file orbit.env \
  -v orbit-data:/var/lib/orbit orbit
curl -fsS --retry 20 --retry-all-errors --retry-delay 1 http://127.0.0.1:8848/health
```

填写数据库地址时注意：

- **数据库在同一台机器上**　使用 `host.docker.internal`，不能写 `127.0.0.1` 或 `localhost`。在容器里，这两个地址指向容器自己。数据库还需要监听容器能访问的地址，并允许这个账号从容器网段登录。
- **数据库在另一个容器里**　让两个容器加入同一个 Docker 网络，地址填写数据库容器的名称，端口填写容器内的端口。
- **数据库在其他机器上**　填写它的主机名，并校验证书。把 CA 证书挂载到容器中，例如 `-v "$PWD/ca.pem:/etc/orbit/ca.pem:ro"`，再按 [PostgreSQL](postgresql.md#连接字符串) 或 [MySQL](mysql.md#连接字符串) 的说明设置 `SSL Mode`。SQL Server 要去掉 `TrustServerCertificate=true`。

`Orbit__NodeId` 要固定。不设置时使用容器的机器名，每次重新创建容器都会变化，控制台会留下离线的旧节点。

### 连同数据库一起启动

还没有数据库时，用 Docker Compose 同时启动 MySQL 和 Orbit。新建一个目录，把下面的内容保存为 `compose.yaml`。

```yaml
services:
  mysql:
    image: mysql:8.4
    restart: unless-stopped
    command: --character-set-server=utf8mb4 --collation-server=utf8mb4_bin
    environment:
      MYSQL_DATABASE: orbit
      MYSQL_USER: orbit
      MYSQL_PASSWORD: ${DB_PASSWORD:?Set DB_PASSWORD in .env}
      MYSQL_RANDOM_ROOT_PASSWORD: "yes"
    volumes:
      - mysql-data:/var/lib/mysql
    healthcheck:
      test: ["CMD-SHELL", "mysqladmin ping -h 127.0.0.1 -uorbit -p$$MYSQL_PASSWORD"]
      interval: 5s
      retries: 20

  orbit:
    image: orbit
    restart: unless-stopped
    depends_on:
      mysql:
        condition: service_healthy
    environment:
      Orbit__AllowRemote: "true"
      Orbit__AdminToken: ${ADMIN_PASSWORD:?Set ADMIN_PASSWORD in .env}
      Orbit__NodeId: orbit-1
      Orbit__Provider: MySQL
      Orbit__ConnectionString: "Server=mysql;Port=3306;Database=orbit;User ID=orbit;Password=${DB_PASSWORD};SSL Mode=Required;Maximum Pool Size=30"
    ports:
      - "127.0.0.1:8848:8848"
    volumes:
      - orbit-keys:/var/lib/orbit/keys

volumes:
  mysql-data:
  orbit-keys:
```

在同一目录生成密码并启动：

```bash
umask 077
printf 'DB_PASSWORD=%s\nADMIN_PASSWORD=%s\n' "$(openssl rand -hex 32)" "$(openssl rand -hex 32)" > .env
docker compose up -d --wait
curl -fsS --retry 20 --retry-all-errors --retry-delay 1 http://127.0.0.1:8848/health
```

数据保存在 `mysql-data` 卷中。`docker compose down` 会保留它，加上 `-v` 则会一起删除。密码只在第一次启动时写入数据库，之后修改 `.env` 中的 `DB_PASSWORD` 不会改变数据库里的密码。

使用 PostgreSQL 或者需要多个节点时，参考[多节点示例](../deploy/README.md)。

### 确认和更换

用账号 `admin` 和自己设置的管理员密码登录。Compose 示例的密码在 `.env` 的 `ADMIN_PASSWORD` 中。控制台左下角显示正在使用的数据库种类。无法启动时，用 `docker logs orbit` 或 `docker compose logs orbit` 查看原因，再对照[故障排查](troubleshooting.md#服务端无法启动)。

修改 `orbit.env` 后，要先用 `docker rm -f orbit` 删除容器，再重新执行 `docker run`。只重启容器不会读取新的内容。`orbit-data` 卷不受影响。

更换数据库不会带走原来的数据。已经在 SQLite 中保存过内容时，先[导出再导入](databases.md#更换数据库)。

## systemd

服务器需要 [ASP.NET Core 10 运行时](https://dotnet.microsoft.com/download/dotnet/10.0)。先在有 .NET 10 SDK 的机器上生成程序文件，再复制到服务器。

```bash
dotnet publish src/Orbit -c Release -p:UseAppHost=false -o publish
sudo useradd --system --home-dir /var/lib/orbit --shell /usr/sbin/nologin orbit
sudo mkdir -p /opt/orbit /etc/orbit
sudo cp -r publish/. /opt/orbit/
```

把参数写入 `/etc/orbit/orbit.env`，只允许 root 读取：

```text
ASPNETCORE_URLS=http://127.0.0.1:8848
Orbit__DataDirectory=/var/lib/orbit/data
Orbit__KeyDirectory=/var/lib/orbit/keys
Orbit__AdminToken=替换为至少 24 位的随机字符
```

创建 `/etc/systemd/system/orbit.service`：

```ini
[Unit]
Description=Orbit
After=network-online.target
Wants=network-online.target

[Service]
User=orbit
WorkingDirectory=/opt/orbit
EnvironmentFile=/etc/orbit/orbit.env
ExecStart=/usr/bin/dotnet /opt/orbit/Orbit.dll
StateDirectory=orbit
StateDirectoryMode=0700
Restart=always
RestartSec=3
TimeoutStopSec=30
NoNewPrivileges=true
ProtectSystem=strict
ProtectHome=true
PrivateTmp=true

[Install]
WantedBy=multi-user.target
```

```bash
sudo chmod 600 /etc/orbit/orbit.env
sudo systemctl daemon-reload
sudo systemctl enable --now orbit
curl -fsS --retry 20 --retry-all-errors --retry-delay 1 http://127.0.0.1:8848/health
journalctl -u orbit -n 50 --no-pager
```

多台服务器组成集群时，每台都这样安装，共用同一个外部数据库，并按[下一节](#多节点的参数)设置参数。

## 多节点的参数

| 参数 | 各节点相同还是不同 | 说明 |
| --- | --- | --- |
| `Orbit__Provider`、`Orbit__ConnectionString` | 相同 | 连接同一个数据库。用 `Maximum Pool Size` [限制连接数](operations.md#设置数据库连接池) |
| `Orbit__ClusterId` | 相同 | 决定节点属于哪个集群 |
| `Orbit__NodeId` | 不同 | 建议使用固定的名称，例如 `orbit-1` |
| `Orbit__AdvertisedAddress` | 不同 | 显示在控制台节点列表中的地址 |
| `Orbit__PeerAddress` | 不同 | 其他节点访问本节点使用的地址，默认与上一项相同。数据库中断时节点之间用它[直接通信](operations.md#节点之间如何保持一致)，防火墙须允许节点之间互相访问 |
| `Orbit__AdminToken`、`Orbit__ConfigKeys`、`Orbit__RequireApproval` | 相同 | 管理员密码、加密密钥和审批开关不一致时，节点会拒绝启动或返回不同结果 |
| `Orbit__UnhealthyAfterMs`、`Orbit__ExpireAfterMs` | 相同 | 实例租约由整个集群共用 |
| `Orbit__KeyDirectory` | 共享同一目录 | 保存登录密钥。无法共享时，让负载均衡把同一用户固定到一个节点 |

应用在 `Endpoints` 中填写全部节点的地址即可，SDK 会自动切换，不需要负载均衡。控制台可以直接打开任意一个节点。

使用负载均衡时，把 `/health/read` 作为健康检查。数据库中断时，它让节点继续处理读取配置、注册和服务发现。服务订阅和配置监听会长时间保持连接，请关闭响应缓冲，并把空闲超时设为 60 秒以上。

## Kubernetes

仓库提供了[示例清单](../deploy/kubernetes.yaml)，包含两个节点和访问它们的服务，使用外部 PostgreSQL。先把清单中的 `image` 改为集群能访问的[镜像地址](#准备镜像)。

```bash
kubectl create namespace orbit
kubectl -n orbit create secret generic orbit \
  --from-literal=connection="${ORBIT_DATABASE:?请提供数据库连接字符串}" \
  --from-literal=admin-token="$(openssl rand -hex 32)"
kubectl -n orbit apply -f deploy/kubernetes.yaml
kubectl -n orbit rollout status statefulset/orbit
```

查看管理员密码，并在本机打开控制台：

```bash
kubectl -n orbit get secret orbit -o jsonpath='{.data.admin-token}' | base64 -d; echo
kubectl -n orbit port-forward service/orbit 8848:8848
```

集群内的应用使用 `http://orbit.orbit:8848` 访问。清单中有几处需要保留的设置：

- **使用 StatefulSet。** 节点重启后名称不变，控制台不会留下一串离线节点。
- **存活检查用 `/health/live`。** 它不访问数据库。如果改用 `/health`，数据库中断时 Kubernetes 会反复重启节点，内存中的配置副本随之丢失。
- **就绪检查用 `/health/read`。** 数据库中断时节点仍能返回配置、登记实例，不应从服务中摘除。
- **服务开启了会话保持。** 各节点的登录密钥不同，同一来源需要访问同一个节点。
- **容器没有额外权限。** 程序目录只读，只有 `/tmp` 和 `/var/lib/orbit` 可以写入。后者保存登录密钥，Pod 重建后控制台需要重新登录。

通过 Ingress 提供 HTTPS 时，把 Ingress 控制器所在的网段填入 [`Orbit__TrustedProxies`](operations.md#通过-https-反向代理访问)，否则控制台登录会返回 403。

## 上线前检查

1. **分开使用账号。** 不要共用管理员密码，为每个人和每个应用创建[独立账号](identity.md)。
2. **使用 HTTPS。** 账号和密码通过请求头传输，不要在公网使用 HTTP。
3. **加密敏感配置。** 正文默认以明文保存，设置 [`Orbit__ConfigKeys`](releases.md#存储密钥和轮换) 后加密存储，并单独备份密钥。
4. **安排备份。** 按[备份与切主](recovery.md)导出快照，并实际演练一次恢复。
5. **接入监控。** 采集 `/metrics` 并[配置告警](operations.md#prometheus-与请求跟踪)。
6. **演练故障。** 停掉一个节点，再短暂断开数据库，确认应用的表现符合预期。

## 升级和停止

正常停止会结束长连接，并立即把节点标记为离线。Docker、systemd 和 Kubernetes 默认的停止方式都是正常停止。设置 `Orbit__DrainSeconds` 后，节点先把长连接[迁到其他节点](operations.md#迁移长连接)再退出，仓库中的 Kubernetes 文件已经设置为 15 秒。

升级时先备份数据库，再停止同一集群的全部节点，然后启动新版本，完整步骤见[升级](upgrade.md)。Kubernetes 默认逐个更新节点，会让新旧版本同时运行，所以要先停止全部节点：

```bash
kubectl -n orbit scale statefulset/orbit --replicas=0
kubectl -n orbit wait --for=delete pod -l app=orbit --timeout=60s
kubectl -n orbit set image statefulset/orbit orbit="${ORBIT_IMAGE:?请提供新镜像}"
kubectl -n orbit scale statefulset/orbit --replicas=2
kubectl -n orbit rollout status statefulset/orbit
```
