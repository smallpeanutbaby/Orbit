# Orbit 0.0.6 服务端参数

**简体中文** · [English](settings.en.md)

[首页](../README.md) · [部署](deployment.md) · [选择数据库](databases.md) · [账号与授权](identity.md) · [运行维护](operations.md) · [备份与恢复](recovery.md)

直接运行 `dotnet run --project src/Orbit` 会启动一个仅本机可访问的 SQLite 节点，地址为 `http://127.0.0.1:8848`。控制台和接口都要求账号和密码，管理员用户名是 `admin`，密码在首次启动时自动生成并写入启动日志。配置正文默认以明文保存。

| 场景 | 需要决定的参数 |
| --- | --- |
| 一台机器试用 | 选择可长期保留的 `DataDirectory`，自动生成的管理员密码也保存在这里 |
| 两个节点提供同一组服务 | 使用同一可写数据库、同一 `ClusterId` 和相同的实例租约。每个节点分配不同的 `NodeId` |
| 通过控制台分配团队权限 | 以 `admin` 登录，通过账号管理授权。多节点使用相同的 `AdminToken` 并共享 `KeyDirectory` |
| 保存敏感配置 | 部署 `ConfigKeys` 并规划轮换，校验所有能操作该集群的节点都能读取现有密文 |
| 定时备份和维护备库 | 指定一个备份发布节点，设置 `Recovery` 下的路径、独立密钥和周期 |

## 配置来源

服务端启动时读取 [appsettings.json](../src/Orbit/appsettings.json)、环境变量和命令行配置。同一参数按命令行、环境变量、应用配置文件的顺序优先取值。变更这些参数后需重启进程，日志级别、流量上限和部分开关可以[不重启修改](operations.md#不重启修改设置)。通过账号 API 改权、发布业务配置等运行期操作无需重启。

以下三种写法将节点名设置为 `alpha-1`。环境变量用两个下划线表示配置层级。连接字符串、密码和密钥应由部署环境注入，避免写入版本库、命令行参数或日志。

| 位置 | 示例 |
| --- | --- |
| JSON | `{"Orbit":{"NodeId":"alpha-1"}}` |
| 环境变量 | `Orbit__NodeId=alpha-1` |
| 命令行 | `dotnet run --project src/Orbit -- --Orbit:NodeId alpha-1` |

### 在 Docker 中挂载配置文件

可以在启动容器之前写好配置文件，再挂载到 `/app/appsettings.Production.json`。文件只需写要修改的参数，其余沿用镜像中的 `appsettings.json`。例如在当前目录创建 `orbit.json`。

```json
{
  "Orbit": {
    "AllowRemote": true,
    "AdminToken": "<random-admin-password>",
    "ClusterId": "prod",
    "NodeId": "prod-1",
    "Provider": "PostgreSQL",
    "ConnectionString": "Host=db.example.internal;Port=5432;Database=orbit;Username=orbit;Password=...;Maximum Pool Size=30"
  }
}
```

从仓库根目录构建镜像并启动容器。使用已发布的镜像时跳过构建，把最后的 `orbit` 换成[镜像地址](deployment.md#准备镜像)。

```bash
docker build --tag orbit .
docker run --detach --name orbit --publish 127.0.0.1:8848:8848 \
  --volume "$PWD/orbit.json:/app/appsettings.Production.json:ro" \
  --volume orbit-data:/var/lib/orbit/data \
  --volume orbit-keys:/var/lib/orbit/keys \
  orbit
```

- **环境变量优先**　镜像已经用环境变量设置了监听地址、数据目录和密钥目录，在文件中修改这三项不会生效，请改用 `--env`。
- **文件权限**　容器使用非特权用户运行，必须能读取这个文件。先用 `docker run --rm --entrypoint id orbit -u` 查询用户 ID，再把文件所有者设为该 ID，权限设为 `0400`。文件中含有密码，不要提交到版本库。
- **重启生效**　修改文件后运行 `docker restart orbit`。
- **只用于服务端参数**　应用的业务配置保存在数据库中，请在启动后通过控制台或[批量导入接口](api.md)写入。

## 监听与集群

| 环境变量 | 默认值 | 规则 |
| --- | --- | --- |
| `ASPNETCORE_URLS` | `http://127.0.0.1:8848` | 使用宿主的 `urls` 配置。多个 HTTP(S) 绝对地址用分号分隔，地址中不得含用户信息 |
| `Orbit__AllowRemote` | `false` | 关闭时只允许回环监听，访问来源须为回环地址，Host 须为 localhost 或回环 IP。开启时不能关闭认证 |
| `Orbit__TrustedProxies` | 未设置 | 可提交 `X-Forwarded-For` 和 `X-Forwarded-Proto` 的代理，用逗号分隔 IP 或 CIDR 网段。未设置时忽略所有转发头。须同时开启 `Orbit__AllowRemote`，不接受 `/0` 和域名 |
| `Orbit__ClusterId` | `default` | 同一数据库内的数据范围。可用 ASCII 字母、数字、点、下划线和连字符，共 1 到 100 个字符 |
| `Orbit__NodeId` | 机器名加连字符和首个监听端口 | 字符规则同集群 ID。同一集群内不能与在线节点重名 |
| `Orbit__AdvertisedAddress` | 第一个监听地址 | 展示在节点列表的地址。使用最长 512 字符的 HTTP(S) 绝对地址，不含用户信息、查询串或片段 |
| `Orbit__PeerAddress` | 同 `Orbit__AdvertisedAddress` | 其他节点访问本节点使用的地址，格式要求相同。数据库中断时，节点之间用它[互相发送实例变化](operations.md#节点之间如何保持一致)。须指向本节点，不能是负载均衡的地址。访问时不使用代理，也不跟随重定向 |

允许其他主机连接时，还需显式配置非回环监听地址。使用 HTTPS 时需同时为宿主或网关提供证书。浏览器请求带有 `Origin` 时，其协议、主机和端口必须与应用收到的请求一致。由代理提供 HTTPS 时须[登记代理地址](operations.md#通过-https-反向代理访问)，部署后先验证登录、写操作和 Cookie 传递。

[Dockerfile](../Dockerfile) 将监听地址改为 `http://0.0.0.0:8848`，数据与票据密钥目录分别为 `/var/lib/orbit/data` 和 `/var/lib/orbit/keys`。使用此监听地址时还应显式提供 `Orbit__AllowRemote=true`。[Compose 示例](../deploy/compose.yaml) 已声明这个参数和管理员密码，宿主映射仅绑定回环地址。

## 存储与运行模式

| 环境变量 | 默认值 | 规则 |
| --- | --- | --- |
| `Orbit__Provider` | `SQLite` | 可用 `SQLite`、`PostgreSQL`、`MySQL`、`SqlServer`（别名 `mssql`）。忽略大小写和两端空白。PostgreSQL 也接受 `postgres`、`pgsql` |
| `Orbit__Mode` | SQLite 为 `Standalone`，外部库为 `Cluster` | 四种库均支持 Cluster。Standalone 仅支持 SQLite。忽略大小写 |
| `Orbit__DataDirectory` | `data` | SQLite 使用目录下的 `orbit.db`。Standalone 还持有 `server.lock` 的独占句柄 |
| `Orbit__ConnectionString` | 未设置 | PostgreSQL、MySQL 和 SQL Server 必须提供非空连接字符串。SQLite 的文件位置由数据目录决定，不能另传非空连接字符串。多节点部署须[限制连接池](operations.md#设置数据库连接池) |

应用以内容根目录解析相对路径。数据目录、票据密钥目录与备份文件都必须在 `wwwroot` 之外。跨机器部署请选择 PostgreSQL、MySQL 或 SQL Server，SQLite 的 Cluster 模式适合同机多进程测试。Standalone 重启会清空临时实例，保留持久实例、配置和账号。

外部数据库需提前创建，账号需要建表、建索引和业务读写权限。PostgreSQL 初始化使用事务级 advisory lock，MySQL 使用连接级命名锁，新表使用 InnoDB 和 `utf8mb4_bin`。启动时会检查必需列及类型。

启动时连不上数据库，服务会自动重试约一分钟，并在日志中记录原因。适用于网络不通、连接超时和数据库正在启动，期间不监听端口。仍连不上时进程退出，请让部署平台自动重启。账号、密码或证书错误会立即退出。

### 数据库中断时继续工作

| 环境变量 | 默认值 | 规则 |
| --- | --- | --- |
| `Orbit__OutageReadMinutes` | 30 | 0 到 1440。数据库中断后，最长用内存继续工作的分钟数。0 表示关闭，包括注册和查询服务 |
| `Orbit__OutageServices` | `true` | 数据库中断时是否继续注册临时实例和查询服务。设为 `false` 时只能读取配置。集群内各节点须相同 |
| `Orbit__OutageCacheMb` | 64 | 1 到 4096。副本中正文占用的内存上限，超出的配置在中断时不能读取 |

只用于 PostgreSQL、MySQL 和 SQL Server，SQLite 不使用这些功能。中断期间各类请求的结果见[运行手册](operations.md#数据库中断时继续工作)。

### 节点内存中的读取

| 环境变量 | 默认值 | 规则 |
| --- | --- | --- |
| `Orbit__ReadCacheMb` | 64 | 0 到 4096。最近读过的配置和实例列表占用的内存上限，0 表示关闭，每次读取都访问数据库 |

四种数据库都可以使用。只响应声明可以接受 1 秒内内容的请求，SDK 会自动声明，规则见[架构说明](architecture.md#节点内存中的读取)。常用的配置和实例列表超过上限时，可以调大。

**修改驱动、连接字符串或集群 ID 只会切换目标，不会搬迁现有数据。** 跨库搬迁请使用[快照恢复流程](recovery.md)。

下面三条 Bash 命令各自启动一个节点，按实际部署任选其一。示例仅监听回环地址。外部库示例假定平台已注入对应的驱动连接字符串和管理员密码。首次试用请选择专用的空数据库。

```bash
# SQLite 单机
Orbit__DataDirectory="$PWD/.orbit-local" dotnet run --project src/Orbit

# PostgreSQL 连接字符串使用 Host、Port、Database、Username、Password 等字段
Orbit__Provider=PostgreSQL Orbit__ConnectionString="${ORBIT_PG_DSN:?未提供 PostgreSQL 连接字符串}" \
  Orbit__ClusterId=alpha Orbit__NodeId=alpha-1 Orbit__AdminToken="${ORBIT_ADMIN_TOKEN:?未提供管理员密码}" \
  dotnet run --project src/Orbit

# MySQL 连接字符串使用 Server、Port、Database、User ID、Password 等字段
Orbit__Provider=MySQL Orbit__ConnectionString="${ORBIT_MYSQL_DSN:?未提供 MySQL 连接字符串}" \
  Orbit__ClusterId=beta Orbit__NodeId=beta-1 Orbit__AdminToken="${ORBIT_ADMIN_TOKEN:?未提供管理员密码}" \
  dotnet run --project src/Orbit
```

[SQL Server 部署与验证](sqlserver.md)使用 `Orbit__Provider=SqlServer`。同一集群使用相同默认架构。启动迁移由事务级 `sp_getapplock` 互斥，文本列使用 Unicode 和区分大小写的排序规则。

### 可选写入共识

| 环境变量 | 默认值 | 作用 |
| --- | --- | --- |
| `Orbit__Consensus__Endpoints` | 未设置 | 用逗号分隔的 3 至 9 个 etcd v3 网关根地址。远端使用 HTTPS，允许本机回环 HTTP。首次接入前先停同一集群其他节点 |
| `Orbit__Consensus__Token` | 未设置 | 可选的网关 Authorization 值。由运行环境注入，过期后需替换并重启 |

首次绑定后，移除地址无法解除绑定。启用前先阅读[写入共识与交接](consensus.md)，规划多数派中断时的处置与容量。

## 两种租约

服务端节点续约控制集群成员状态。业务实例续约决定端点能否被发现。两组时间均为整数毫秒，单独调整一组不会修改另一组。

| 环境变量 | 默认值 | 校验与影响 |
| --- | --- | --- |
| `Orbit__NodeHeartbeatMs` | 2000 | 100 到 60000。服务端向共享数据库续约的间隔。所有节点连续三个间隔都没有续约成功时，视为数据库中断，[实例租约暂停计时](operations.md#数据库中断时继续工作) |
| `Orbit__NodeTimeoutMs` | 10000 | 至少为节点心跳间隔的 3 倍。达到阈值时成员离线 |
| `Orbit__DrainSeconds` | 0 | 收到停止信号后继续服务的秒数，0 到 300。期间把长连接[迁到其他节点](operations.md#迁移长连接)，就绪检查返回 503。为 0 时立即停止 |
| `Orbit__UnhealthyAfterMs` | 15000 | 至少 300。临时实例失联达到阈值后标记为不健康 |
| `Orbit__ExpireAfterMs` | 30000 | 必须大于不健康阈值。达到阈值后临时实例不再出现在发现结果中 |
| `Orbit__DisconnectGraceMs` | 2000 | 1000 到 60000，或为 0。应用[开启断线移除](discovery.md#进程崩溃后立即移除)后，代表实例的连接断开多久才移除实例。为 0 时不提前移除。集群中所有节点使用相同的值 |

推荐的业务心跳间隔为 `min(5000, UnhealthyAfterMs / 3)`，整数除法向下取整。客户端以续约响应的 `intervalMs` 为准。每三轮节点续约清理过期实例及超过 30 天的审计，读取实例时会直接核对有效期。

同集群节点必须使用相同的运行模式和业务实例租约。集群模式下更改业务实例租约，先停止所有节点并等待旧租约失效，再用新阈值执行 `Orbit__Recovery__Action=lease`。实际变更时会清空节点记录和临时实例，持久实例保留。最后让所有节点使用新阈值恢复服务。单机模式重启即可应用新阈值。

## 认证、授权与审批

| 环境变量 | 默认值 | 行为 |
| --- | --- | --- |
| `Orbit__AdminToken` | SQLite 自动生成，外部数据库必填 | 管理员 `admin` 的密码。管理员可管理账号、命名空间、离线节点及同库其他集群，审核他人申请 |
| `Orbit__WriterToken` | 未设置 | 可选的共享账号 `writer` 的密码，可读写入口集群内所有业务资源，不能执行管理员操作 |
| `Orbit__ReaderToken` | 未设置 | 可选的共享账号 `reader` 的密码，可读入口集群内所有业务资源并监听配置 |
| `Orbit__AllowAnonymous` | `false` | 设为 `true` 时关闭认证，控制台和接口都不需要账号，本机的所有请求都有管理权限。只适合隔离的本机测试，不能与 `Orbit__AllowRemote=true` 或角色密码同时设置 |
| `Orbit__KeyDirectory` | 未设置 | 默认仅在当前进程保留 Cookie 保护密钥。配置后需具备目录读写权限 |
| `Orbit__RequireApproval` | `false` | 须保持认证开启。直接发布、删除、导入和恢复配置返回 409，改为提交申请，由另一位[审批人](identity.md#设置审批人)批准 |
| `Orbit__ConfigKeys` | 未设置 | 默认正文不加密。启用后保护稳定配置、历史修订和发布申请中的正文 |

三个密码须互不相同，每个长度 24 到 512 个非空白可打印 ASCII 字符。设置 `writer` 或 `reader` 时必须同时设置 `Orbit__AdminToken`。使用 SQLite 且没有设置时，首次启动生成管理员密码，写入启动日志，并保存在数据目录的 `admin-password` 文件中，见[管理员账号](identity.md#管理员账号)。关闭认证后不能管理动态账号或切换同库其他集群。团队隔离时只由管理员使用 `admin`，并创建[个人和服务账号](identity.md)，不要向业务方分发覆盖全入口集群的共享账号。

控制台 Cookie 名为 `orbit.<ClusterId>`，启用 HttpOnly、SameSite=Strict，Secure 在应用直接收到 HTTPS 请求，或已登记的代理报告 HTTPS 时启用。会话固定四小时，访问不续期。多节点需共享密钥目录、集群 ID 和管理员密码。更换密码并重启后，已更新的节点会拒绝用旧密码签发的票据。动态账号更改授权或撤销后，其他节点在下一次请求重新核对账号版本。

**正文密钥。** `Orbit__ConfigKeys` 接受以逗号分隔的 Base64 字符串，每项解码为 32 字节且不能重复。首项用于 AES-256-GCM 新写入，其余项读取旧版本。启动时按本节点所属集群分批重写尚未使用首个密钥的配置和申请正文，保留修订号。已有密文时必须提供相应密钥。旧 SQLite 导入源表、元数据、审计、控制台导出文件和其他备份仍需独立保护。

**轮换。** 确保同一集群和跨集群管理入口使用一致的密钥与审批策略。先让所有相关节点读取包含新旧两项的密钥环，并保留旧密钥在首位。再停掉目标集群所有节点，统一将新密钥调到首位并重启，确认各集群完成迁移和读取验证。旧备份仍可能需要原密钥，请保留受控副本。配置加密与发布策略详见[发布说明](releases.md)。

## 持久实例主动探活

默认没有探活目标。部署者可以在 `Orbit:HealthChecks` 数组声明固定的端点。每个节点最多 256 个目标，不能重复指定同一实例。多个节点可以配置相同的目标，一个节点停机后由其他节点继续检查，只是端点会收到更多次请求。两个节点的网络不同、结果不一致时，健康状态会反复变化，此时只让一个节点检查。以下是可合并到应用配置文件的片段。

```json
{
  "Orbit": {
    "HealthChecks": [
      {
        "Service": "orders",
        "Ip": "127.0.0.1",
        "Port": 18081,
        "Path": "/health",
        "IntervalMs": 10000,
        "TimeoutMs": 2000,
        "Successes": 2,
        "Failures": 3
      }
    ]
  }
}
```

通过环境变量配置第一项时，使用 `Orbit__HealthChecks__0__Service` 等名称，第二项的索引是 1。表中字段均位于各自数组项下。

| 字段 | 默认值 | 规则 |
| --- | --- | --- |
| `Service`、`Ip`、`Port` | 必填 | 注册的服务名、IPv4 或 IPv6 地址、1 到 65535 的端口 |
| `NamespaceId`、`Group`、`Zone` | `public`、`DEFAULT_GROUP`、`DEFAULT` | 三项必须与注册信息一致 |
| `Scheme` | `http` | 检查方式，小写的 `http`、`https`、`tcp` 或 `mysql`。后两种从 0.0.7 起可用 |
| `Path` | `/health` | 用于 `http` 和 `https`。以单个斜线开头，不含查询串、片段、反斜线或控制字符 |
| `Username`、`Password`、`Database` | 无 | 用于 `mysql`，`Username` 必填 |
| `Query` | `SELECT 1` | 用于 `mysql`，登录后执行的查询 |
| `IntervalMs` | 10000 | 500 到 3600000 |
| `TimeoutMs` | 2000 | 100 到当前 `IntervalMs` |
| `Successes` | 2 | 连续成功次数，1 到 100 |
| `Failures` | 3 | 连续失败次数，1 到 100 |

只有已注册、启用且 `ephemeral=false` 的实例会被探测。探测不会自动注册实例，服务注册请求也不能临时改写探测地址。写了对当前方式没有作用的字段时，节点不会启动，日志会指出是哪个字段。

| 检查方式 | 怎样算正常 | 适合 |
| --- | --- | --- |
| `http`、`https` | 发送 GET，只看响应头，返回 2xx。不跟随重定向，证书无效算失败 | 提供健康检查路径的应用 |
| `tcp` | 能建立连接，随后立即断开，不发送数据 | Redis、消息队列和其他没有 HTTP 接口的程序 |
| `mysql` | 能登录，并且查询返回一行，第一列不是 0、空字符串或 `NULL` | MySQL 和兼容它的数据库 |

每次检查 MySQL 都新建连接，因此也能发现密码失效和连接数用尽。请为它准备只能登录的账号，不要使用业务账号。要把流量只发给可以写入的主库，把查询改为判断只读状态：

```json
{
  "Service": "orders-db",
  "Ip": "10.0.0.21",
  "Port": 3306,
  "Scheme": "mysql",
  "Username": "orbit_health",
  "Password": "从部署平台的密钥注入",
  "Query": "SELECT @@global.read_only = 0"
}
```

主库和备库都按这段配置登记为 `orders-db` 的持久实例。切换主库后，新主库变为健康，旧主库变为不健康，`availableOnly=true` 的查询和订阅随之更新。默认连续失败 3 次、每 10 秒一次，要更快切换时减小 `IntervalMs`。

探活失败的原因显示在[告警](operations.md#持久实例探活)中，例如“无法连接”“超时”“HTTP 503”或 `MySQL 1045`。最后一种是 MySQL 的错误码，1045 表示用户名或密码不正确。

## 快照与离线维护

| 环境变量 | 默认值 | 规则 |
| --- | --- | --- |
| `Orbit__Recovery__Action` | `serve` | 支持下表六个动作，忽略大小写 |
| `Orbit__Recovery__IntervalSeconds` | 0 | 0 到 86400。serve 下 0 关闭周期备份。follow 下必须为正数 |
| `Orbit__Recovery__MaxAgeSeconds` | 300 | 至少 1。备库快照超过此时效时拒绝提升。数据很多时按[导入时间](recovery.md#接入跨区文件通道)调大 |
| `Orbit__Recovery__Path` | `backup/latest.orbit` | 指向静态资源目录之外的文件，扩展名须为小写 `.orbit` |
| `Orbit__Recovery__Key` | 未设置 | 独立的 32 字节密钥，使用 Base64 编码。写入或读取快照时必需 |

只有 `serve` 提供 HTTP 服务。所有动作都先读取通用部署选项，执行离线命令时也要核对目标数据库、集群 ID、模式和租约。具体操作顺序、恢复检查与切换条件见[恢复手册](recovery.md)。

| 动作 | 用途 |
| --- | --- |
| `serve` | 正常启动。周期大于 0 时启用后台备份，需要快照路径和密钥 |
| `backup` | 从主库导出当前集群的一份快照后退出 |
| `restore` | 将快照应用到专用备库。首次使用空数据库，恢复完成后仍处于备库状态 |
| `follow` | 周期读取并应用更新的快照，记录快照时间 |
| `promote` | 隔离原主库后显式提升备库。要求已应用快照且其时间在允许范围内 |
| `lease` | 在无在线成员时修改 Cluster 模式的业务实例租约，保留持久实例 |

## 流量上限

默认不限。每个节点分别计算，为 0 表示不限。如何选择数值见[限制节点的流量](operations.md#限制节点的流量)。

| 环境变量 | 默认值 | 作用 |
| --- | --- | --- |
| `Orbit__Limits__Mode` | `Off` | `Observe` 只统计超出的次数，`Enforce` 拒绝超出的请求并返回 429 |
| `Orbit__Limits__Connections` | 0 | 同时保持的推送连接和长轮询总数 |
| `Orbit__Limits__ConnectionsPerIp` | 0 | 同一来源 IP 同时保持的推送连接和长轮询数量 |
| `Orbit__Limits__ReadsPerSecond` | 0 | 每秒读取单条配置和查询实例的次数 |
| `Orbit__Limits__RegistrationsPerSecond` | 0 | 每秒注册和修改实例的次数 |
| `Orbit__Limits__ManagementPerSecond` | 0 | 每秒的其他请求数，例如发布配置、查询列表和控制台操作 |
| `Orbit__Limits__RequestsPerIpPerSecond` | 0 | 同一来源 IP 每秒的请求数，包含以上三类 |

心跳、注销、登录、节点身份、健康检查、指标和运行设置不受这些上限影响。

## DNS 服务

默认关闭。从 0.0.7 起可用，用法见[通过 DNS 查询服务](dns.md)。

| 环境变量 | 默认值 | 作用 |
| --- | --- | --- |
| `Orbit__Dns__Listen` | 空 | 监听地址，例如 `127.0.0.1:8653`，多个用逗号分隔。同时使用 UDP 和 TCP。本机以外的地址须同时设置 `Orbit__AllowRemote=true` |
| `Orbit__Dns__Suffix` | `orbit` | 名称的后缀，只答复以此结尾的查询 |
| `Orbit__Dns__Namespaces` | `public` | 允许查询的命名空间，多个用逗号分隔。查询时省略命名空间表示第一个 |
| `Orbit__Dns__TtlSeconds` | 5 | 调用方可以缓存结果的秒数，0 到 300 |

DNS 查询没有账号，请限制能访问这个端口的机器。

## 固定限制与排查

下列值由代码限定，没有对应的启动开关。请求字段和分页参数见 [HTTP API](api.md)。

| 项目 | 约束 |
| --- | --- |
| 登录 | 每个节点、每个来源 IP 每分钟最多 12 次。超出返回 429。未登记代理时，同一代理后的用户共用额度 |
| 请求与标识 | 请求体上限 1 MiB，业务标识通常 1 到 200 字符，空间描述最多 400 字符 |
| 实例 | 权重 0 到 10000，字符串元数据序列化后最多 16 KiB |
| 配置 | UTF-8 正文最多 256 KiB，每键保留最近 30 次修订，含删除记录 |
| 长轮询 | 每批 1 到 256 项，等待 0 到 30000 毫秒，默认 30000 |
| 分页 | 页号 1 到 1000000。每页服务默认 20、最多 1000，配置默认 50、导出默认 100，两者最多 100 |
| 审计 | 概览最近 100 条。游标查询默认 50 条、最多 200 条。管理员可访问 |

启动后执行 `curl -fsS --max-time 5 http://127.0.0.1:8848/health`。此检查同时关注本进程续约时效、数据库会话归属和节点租约有效期，数据库查询限时两秒。若收到 503，检查数据库可达性、节点续约和 [运行指标](operations.md)。若进程在监听前退出，先看首条启动错误，再核对[宿主选项](../src/Orbit/Hosting/ServerOptions.cs)、[探活目标](../src/Orbit/Hosting/ProbeTarget.cs)、[恢复参数](../src/Orbit/Hosting/RecoveryOptions.cs)与[正文密钥](../src/Orbit.Infrastructure/Persistence/ConfigProtection.cs)。
