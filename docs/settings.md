# Orbit 0.3 服务端配置参考

本页列出服务端启动参数、默认值和校验规则。第一次本机试用可以直接运行仓库根目录下的 `dotnet run --project src/Orbit`。默认地址为 `http://127.0.0.1:8848`，存储使用本机 SQLite，认证关闭。**本机进程可以读写当前集群的全部数据。**

| 使用场景 | 重点设置 |
| --- | --- |
| 本机单进程 | 默认配置即可。需要固定数据位置时指定 `Orbit__DataDirectory` |
| 同一数据库的多个节点 | 指定外部数据库、相同的集群 ID 和实例租约。每个进程使用唯一的节点 ID |
| 允许其他主机访问 | 同时设置非回环监听地址、`Orbit__AllowRemote=true` 和管理员令牌，并安排 HTTPS 与网络访问控制 |
| 浏览器切换节点后继续登录 | 使用同一集群 ID、一致的角色配置、共享的票据密钥目录，以及可携带同一 Cookie 的访问入口 |

## 配置来源和生效时间

服务端在启动时读取 [appsettings.json](../src/Orbit/appsettings.json) 和 ASP.NET Core 的配置源。对同一个 Orbit 参数，命令行覆盖环境变量，环境变量覆盖应用配置文件。修改后重启相应进程。连接字符串与角色令牌请通过部署平台的密钥配置提供，不要写入代码、命令历史或示例文件。

以下三种写法都将节点 ID 设为 `alpha-1`。

| 位置 | 写法 |
| --- | --- |
| JSON 配置 | `{"Orbit":{"NodeId":"alpha-1"}}` |
| 环境变量 | `Orbit__NodeId=alpha-1` |
| 命令行 | `dotnet run --project src/Orbit -- --Orbit:NodeId alpha-1` |

环境变量用两个下划线表示层级。监听地址使用宿主的 `urls` 设置，例如 `dotnet run --project src/Orbit -- --urls http://127.0.0.1:8849`。下文默认值适用于从源码或发布目录直接启动且没有额外覆盖的环境。容器镜像另有默认值，见下节。

## 监听地址、集群与节点身份

| 环境变量 | 默认值 | 行为和约束 |
| --- | --- | --- |
| `ASPNETCORE_URLS` | `http://127.0.0.1:8848` | 一个或多个绝对 HTTP(S) 地址，多地址用分号隔开。不得嵌入用户凭据。关闭远程访问时每个地址都须指向回环接口 |
| `Orbit__AllowRemote` | `false` | 设为 `true` 必须启用认证。只打开开关不会自动修改监听地址 |
| `Orbit__ClusterId` | `default` | 服务端集群 ID，决定数据库中可见的数据范围。不同 ID 可以共用数据库，各自维护业务记录 |
| `Orbit__NodeId` | 机器名与第一个监听地址的端口，以连字符连接 | 同一集群内使用唯一、稳定的名称。集群模式拒绝另一个仍在线的同名节点 |
| `Orbit__AdvertisedAddress` | 第一个监听地址 | 节点列表中的展示地址，须为绝对 HTTP(S) 地址，最长 512 字符，不能含用户凭据、查询参数或片段。它不会改变端口绑定，也不会替客户端配置访问入口 |

集群 ID 和节点 ID 均为 1 至 100 个字符，只接受 ASCII 字母、数字、点、下划线和连字符。机器名包含其他字符时请显式指定节点 ID。业务实例的可用区 `zone` 与服务端的 `ClusterId` 分开设置。

默认本机模式同时检查远端 IP 与请求的 Host。启用远程访问后仍执行来源检查。浏览器请求携带 `Origin` 时，其协议、主机和端口须与应用收到的请求一致。请求头 `Sec-Fetch-Site` 为 `same-site` 或 `cross-site` 时会被拒绝。通过反向代理访问时，检查应用实际收到的协议与主机，并从浏览器地址栏直接打开控制台。配置 HTTPS 监听前请为宿主提供可用证书。

[Dockerfile](../Dockerfile) 将监听地址设为 `http://0.0.0.0:8848`，数据目录设为 `/var/lib/orbit/data`，密钥目录设为 `/var/lib/orbit/keys`。沿用该监听地址启动容器还需设置 `Orbit__AllowRemote=true` 和 `Orbit__AdminToken`。[部署示例](../deploy/README.md) 额外限定宿主机端口映射，并为同一集群的节点挂载共享密钥卷。

## 数据库和运行模式

| 环境变量 | 默认值 | 行为和约束 |
| --- | --- | --- |
| `Orbit__Provider` | `SQLite` | 接受 `SQLite`、`PostgreSQL`、`MySQL`，忽略大小写和两端空格。PostgreSQL 还支持 `postgres` 和 `pgsql` |
| `Orbit__Mode` | SQLite 用 `Standalone`，外部数据库用 `Cluster` | `Standalone` 仅用于 SQLite。三种驱动都接受 `Cluster`。值忽略大小写 |
| `Orbit__DataDirectory` | `data` | SQLite 在此目录创建 `orbit.db`，单机模式另持有 `server.lock` 的独占句柄。外部数据库不使用该文件 |
| `Orbit__ConnectionString` | 未设置 | PostgreSQL 与 MySQL 必须指定非空连接字符串。SQLite 拒绝非空连接字符串，文件位置由数据目录决定 |

数据目录和下文的票据密钥目录都以应用内容根目录解析相对路径，不能位于 `wwwroot` 内。多次部署时建议使用固定绝对路径。SQLite 目录需有读写权限。单机重启清空临时实例，持久实例和配置仍在数据库中。SQLite 的集群模式适合同机多进程测试，跨主机部署请选择共享的 PostgreSQL 或 MySQL 可写库。

**切换数据库或集群 ID 不会迁移已有数据。** 启动时会创建缺少的表，现有表不会自动修正列类型。外部数据库需要事先建好，并授予应用连接、使用目标模式、建表、索引和业务读写权限。PostgreSQL 初始化使用事务级咨询锁。MySQL 初始化要能取得命名锁，建表使用 InnoDB、utf8mb4 和 `utf8mb4_bin` 排序规则。

### 三种数据库的启动示例

以下命令使用 Bash，在仓库根目录运行。每次选一个示例。括号使示例内的环境变量仅对本次运行生效。使用全新的测试目录或数据库，首次启动会写入数据。应用可从环境继承其他设置，请先检查是否已配置同名变量。

**SQLite 单机。** 选择一个本机专用目录。示例保持回环监听。

```bash
(
  unset Orbit__ConnectionString
  export Orbit__Provider=SQLite
  export Orbit__Mode=Standalone
  export Orbit__DataDirectory="$HOME/.local/share/orbit-lab"
  export Orbit__NodeId=local-1
  dotnet run --project src/Orbit -- --urls http://127.0.0.1:8848
)
```

**PostgreSQL 集群节点。** 示例将部署平台提供的 `ORBIT_PG_DSN` 和 `ORBIT_ADMIN_TOKEN` 映射为应用参数。连接字符串按 Npgsql 语法提供，例如 `Host=127.0.0.1;Port=5432;Database=orbit;Username=orbit_app;Password=<数据库密码>`。

```bash
(
  export Orbit__Provider=PostgreSQL
  export Orbit__Mode=Cluster
  export Orbit__ConnectionString="${ORBIT_PG_DSN:?请先提供 PostgreSQL 连接字符串}"
  export Orbit__AdminToken="${ORBIT_ADMIN_TOKEN:?请先提供管理员令牌}"
  export Orbit__ClusterId=alpha
  export Orbit__NodeId=alpha-1
  dotnet run --project src/Orbit -- --urls http://127.0.0.1:8848
)
```

**MySQL 集群节点。** 将 `ORBIT_MYSQL_DSN` 设为完整的 MySqlConnector 连接字符串，例如 `Server=127.0.0.1;Port=3306;Database=orbit;User ID=orbit_app;Password=<数据库密码>`。

```bash
(
  export Orbit__Provider=MySQL
  export Orbit__Mode=Cluster
  export Orbit__ConnectionString="${ORBIT_MYSQL_DSN:?请先提供 MySQL 连接字符串}"
  export Orbit__AdminToken="${ORBIT_ADMIN_TOKEN:?请先提供管理员令牌}"
  export Orbit__ClusterId=alpha
  export Orbit__NodeId=alpha-1
  dotnet run --project src/Orbit -- --urls http://127.0.0.1:8848
)
```

在同机启动第二个外部库节点时，沿用同一驱动、数据库、集群 ID 和角色设置，改用 `Orbit__NodeId=alpha-2` 与端口 `8849`。以上三个示例都只监听本机。部署到多台主机时，请按实际网络设置数据库主机、监听地址和展示地址。

## 两类心跳与过期时间

以下参数均为整数，单位为毫秒。节点心跳由 Orbit 后台任务发送。临时业务实例由业务客户端续约。调整其中一类的时间不会调整另一类。

| 环境变量 | 默认值 | 校验规则与作用 |
| --- | ---: | --- |
| `Orbit__NodeHeartbeatMs` | 2000 | 100 至 60000。Orbit 节点续约周期 |
| `Orbit__NodeTimeoutMs` | 10000 | 至少为节点续约周期的 3 倍。距上次成功加入或续约达到此时长时，节点不再就绪 |
| `Orbit__UnhealthyAfterMs` | 15000 | 至少 300。临时实例距最后心跳达到此阈值时标为不健康 |
| `Orbit__ExpireAfterMs` | 30000 | 严格大于不健康阈值。临时实例达到此阈值时从发现结果中移除 |

**启动前核对已有集群策略。** 首次启动会将运行模式与两个业务实例阈值登记到 `orbit_clusters`。集群模式再次启动时须匹配登记值。即使同时修改所有节点的环境变量，也不会覆盖已登记的策略。独占的 SQLite 单机模式允许重启时更新两个业务实例阈值。需要迁移时先参阅[运维指南](operations.md)。

- 临时实例通过 `POST /api/v1/instances/heartbeat` 续约。按响应的 `intervalMs` 安排下次请求，其值取不健康阈值的三分之一向下取整与 5000 中的较小者。默认是 5000。返回 404 时核对实例键并重新注册。
- 发现查询按数据库时间即时判断过期。后台任务在入群时和每三轮节点续约时清理过期记录。持久实例不按心跳过期，需要管理者维护健康标记。
- 节点正常退出会尝试主动释放本次会话。进程异常退出后，其他节点等待该节点的超时阈值。若旧进程发现同名节点会话已被替换，它会停止服务。
- `GET /health` 读取本进程最近一次成功入群或续约的时间，不直接查询数据库。数据库短暂不可用时，业务接口可能先报错，健康检查稍后才从 200 变为 503。

## 角色、令牌和浏览器会话

| 环境变量 | 默认值 | 作用 |
| --- | --- | --- |
| `Orbit__AdminToken` | 未设置 | 启用 `admin`。管理实例、配置、命名空间，并可在同一数据库内切换已登记的集群 |
| `Orbit__WriterToken` | 未设置 | 启用 `writer`。可读当前集群，可注册、续约、修改、注销实例，以及发布和删除配置 |
| `Orbit__ReaderToken` | 未设置 | 启用 `reader`。可读当前集群和使用 `POST /api/v1/configs/watch` 监听配置 |
| `Orbit__KeyDirectory` | 未设置 | 未设置时登录票据密钥仅在当前进程有效。设置后由应用创建目录并保存密钥，进程需要读写权限 |

角色令牌必须各不相同，长度为 24 至 512 个可打印 ASCII 字符，不含空白和控制字符。启用任一角色时须同时启用 `admin`。所有角色令牌均为空时，本机请求拥有当前集群的管理员操作权限，但不能跨集群管理。共享角色只能在审计中识别角色，无法区分个人。共用数据库的集群应属于同一管理信任范围。

**API 客户端**使用 `Authorization: Bearer <角色令牌>`。指定认证头后会优先验证它，失败时不会回退到已存在的浏览器 Cookie。启用认证的管理员可用 `X-Orbit-Cluster` 指定同库的目标集群。不要在命令行参数或 URL 中直接放置真实令牌。

**控制台**使用小写角色名和对应令牌登录。`POST /api/v1/session` 建立会话，`DELETE /api/v1/session` 退出。登录入口按每个来源 IP、每个进程的固定一分钟窗口限制 12 次请求，超出返回 429。使用 Cookie 访问受保护的非 GET 路由时，网页自动添加 `X-Orbit: console`。

票据有效期为 4 小时，访问不会延长有效期。Cookie 名为 `orbit.<ClusterId>`，启用 HttpOnly 和 SameSite=Strict，Secure 标志取决于应用收到的请求是否为 HTTPS。切换节点时，需要同一集群的节点共享密钥目录、保持角色配置一致，且浏览器能向目标入口发送原 Cookie。

票据保存角色名。仅更换同一角色的令牌不会立即撤销已经签发的有效票据。删除一个可选角色的配置并重启后，该节点会拒绝该角色。**清空所有角色令牌会关闭认证**，启用远程访问的进程会在启动校验时失败。

## 固定限制和排查

下列限制由当前代码规定，没有对应的 `Orbit__` 开关。完整参数和响应见 [HTTP 接口](api.md)。

| 项目 | 限制 |
| --- | --- |
| 请求体 | Kestrel 上限 1 MiB。业务写入使用 JSON，拒绝未知字段，数字或布尔值使用原生类型 |
| 业务标识 | 命名空间、分组、服务、可用区、配置键通常为 1 至 200 个字符，去除首尾空白后不能含控制字符。命名空间描述最长 400 字符 |
| 服务实例 | 端口 1 至 65535，权重 0 至 10000。元数据是字符串字典，服务端序列化后最多 16 KiB |
| 配置正文 | UTF-8 编码后最多 256 KiB。每个键最多保留 30 次变更，含删除标记 |
| 配置监听 | 每次 1 至 256 个键，`timeoutMs` 为 0 至 30000，默认 30000 |
| 服务分页 | `page` 为 1 至 1000000，默认 1。`pageSize` 为 1 至 1000，默认 20 |
| 操作审计 | 控制台返回当前命名空间最近 100 条。后台清理超过 30 天的记录 |

启动后先执行 `curl --max-time 5 -fsS http://127.0.0.1:8848/health` 检查节点就绪，再用控制台“集群节点”或 `GET /api/v1/clusters` 检查共享库读请求。启用认证后，第二项检查需要登录或携带角色令牌。

| 现象 | 优先检查 |
| --- | --- |
| 进程启动前就退出 | 查看首条启动错误。核对绑定地址、远程开关、管理令牌、目录权限和时间阈值。检查数据库是否已创建及账号是否有初始化权限 |
| SQLite 报独占冲突 | 核对解析后的数据目录，检查是否已有进程持有文件句柄。不要仅凭锁文件存在就删除它 |
| 同名在线节点或集群策略冲突 | 检查节点 ID 是否重复。异常退出时等待旧租约到期。策略冲突时核对数据库已有的模式和实例阈值 |
| 401、403 或切换节点后重新登录 | 核对角色是否启用、令牌是否对应、请求来源、集群权限和票据密钥目录。登录限流 429 时等待下个窗口 |
| 400、413 或 415 | 查看响应中的 `detail`，核对字段拼写、JSON 类型、请求体和正文大小、`Content-Type` |
| 健康检查为 200 但业务请求为 503 | 检查数据库连接、可写性、锁等待和最近的续约日志，继续按[运维指南](operations.md)验证读写 |

## 实现位置

- [启动参数及约束](../src/Orbit/Hosting/ServerOptions.cs)、[应用入口](../src/Orbit/Program.cs)、[数据库驱动选择](../src/Orbit.Infrastructure/Database/DatabaseOptions.cs)
- [模式和租约策略登记](../src/Orbit.Infrastructure/Schema/Migrator.cs)、[节点后台任务](../src/Orbit/Hosting/NodeWorker.cs)、[业务实例租约](../src/Orbit.Domain/Naming/LeasePolicy.cs)
- [角色令牌校验](../src/Orbit/Security/Access.cs)、[会话和登录限流](../src/Orbit/Security/AccountEndpoints.cs)、[权限判定](../src/Orbit/Security/ScopeMiddleware.cs)、[来源检查](../src/Orbit/Http/RequestBoundary.cs)
