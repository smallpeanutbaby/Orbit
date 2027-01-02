# Orbit 运行手册

**简体中文** · [English](operations.en.md)

**值班时先确认范围。** 控制台顶栏显示正在管理的服务端集群与命名空间。节点详情和审计属于所选集群。入口告警、`/health`、`/metrics` 和 `/api/v1/identity` 描述接收这次请求的进程。排查单个节点时直连它的地址，避免负载均衡把连续请求分给不同进程。

## 首次上线

容器、systemd 和 Kubernetes 的安装步骤见[部署](deployment.md)。先为 Orbit 准备独立的 [PostgreSQL](postgresql.md#准备数据库)、[MySQL](mysql.md#准备数据库) 或 [SQL Server](sqlserver.md#准备数据库) 库。建表和迁移需要 DDL 权限，日常读取与写入需要相应的表和序列权限。避免将数据库凭据放入命令历史或代码仓库。

以 PostgreSQL 为例，下面的服务监听本机，数据库连接串、管理员密码和配置密钥由运行环境注入。MySQL 使用 `Orbit__Provider=MySQL` 和对应的 MySqlConnector 连接串。参数细节见[部署设置](settings.md)。

```bash
export Orbit__Provider=PostgreSQL Orbit__Mode=Cluster
export Orbit__ClusterId=orders Orbit__NodeId=orders-01
export Orbit__ConnectionString="${ORBIT_DATABASE:?missing database connection}"
export Orbit__AdminToken="${ORBIT_ADMIN_TOKEN:?missing admin password}"
export Orbit__ConfigKeys="${ORBIT_CONFIG_KEYS:?missing config keyring}"
export Orbit__AdvertisedAddress=http://127.0.0.1:8848
dotnet run --project src/Orbit -c Release --no-restore
```

1. 启动一个节点，等待 `/health` 返回 200。核对身份、数据库、版本及目标业务数据。建表失败时先看启动日志，避免循环重启。
2. 增加节点时共用数据库、集群 ID、租期、管理员密码、审批策略和正文密钥。每个节点单独设置 `NodeId`、监听地址和对外展示地址。需要跨节点复用浏览器会话时，持久化并共享同集群的 `KeyDirectory`。
3. 需要远程连接时，显式开启 `Orbit__AllowRemote=true`，使用管理网络和 TLS。由代理提供 HTTPS 时，按[下一节](#通过-https-反向代理访问)登记代理地址，否则控制台登录返回 403。
4. 从不同节点分别登记和读取同一个测试实例。再关停一个节点，确认客户端能从其他节点发现实例。数据库不可用时，同库所有节点都可能同时失去就绪状态，按[容灾手册](recovery.md)处理。

## 通过 HTTPS 反向代理访问

代理负责 HTTPS 时，Orbit 收到的是 HTTP 请求和代理的 IP。登记代理地址后，Orbit 才会采用代理提交的 `X-Forwarded-Proto` 和 `X-Forwarded-For`，用于核对浏览器来源、设置 Cookie 的 Secure 属性，并按真实客户端限制登录次数。以下示例中 nginx 与 Orbit 在同一主机。

```bash
export ASPNETCORE_URLS=http://127.0.0.1:8848
export Orbit__AllowRemote=true
export Orbit__AdminToken="${ORBIT_ADMIN_TOKEN:?missing admin password}"
export Orbit__TrustedProxies=127.0.0.1
```

```nginx
server {
    listen 443 ssl;
    server_name orbit.example.com;
    ssl_certificate     /etc/nginx/tls/orbit.crt;
    ssl_certificate_key /etc/nginx/tls/orbit.key;

    location / {
        proxy_pass http://127.0.0.1:8848;
        proxy_http_version 1.1;
        proxy_set_header Host $http_host;
        proxy_set_header X-Forwarded-For $remote_addr;
        proxy_set_header X-Forwarded-Proto $scheme;
        proxy_set_header Connection "";
        proxy_buffering off;
    }
}
```

- **只登记代理本身。** `Orbit__TrustedProxies` 填写 Orbit 实际看到的对端地址，可用逗号分隔多个 IP 或 CIDR 网段。能从这些地址连接的程序都可以冒充任意客户端 IP，不要填写办公网或整个内网。容器部署时对端通常是网桥网关或代理容器所在网段，还应避免客户端绕过代理直接访问 Orbit 端口。
- **代理必须重写或追加转发头。** 直接透传客户端提交的 `X-Forwarded-For` 会让登录限流失效。经过多级代理时登记每一级，内层代理向 `X-Forwarded-For` 追加来源，并保留外层的 `X-Forwarded-Proto`。
- **原样传递 Host。** 使用非默认端口时须包含端口，nginx 用 `$http_host`。Orbit 不读取 `X-Forwarded-Host`。
- **验证结果。** 在浏览器登录并发布一条测试配置，在开发者工具中确认 Cookie 带有 Secure。登录提示“浏览器使用 HTTPS，但服务端收到的是 HTTP”时，检查登记的地址和 `X-Forwarded-Proto`。

## 数据库中断时继续工作

使用 PostgreSQL、MySQL 或 SQL Server 时，每个节点会在内存中保留本集群的配置和实例登记。数据库连不上或 3 秒内没有响应时，节点改用内存响应，应用重启后仍能取得配置、注册自己并找到其他服务。数据库恢复后自动改回。

| 请求 | 数据库中断期间 |
| --- | --- |
| 读取单个配置 | 返回副本中的内容，灰度规则照常生效。响应头 `X-Orbit-Captured-At` 是副本最后一次核对的时间 |
| 读取副本中没有的配置 | 返回 503，不会返回 404，避免应用误以为配置已被删除 |
| 注册、心跳、修改和注销临时实例 | 照常处理，结果立即发给其他节点。恢复后写回数据库 |
| 查询服务和实例 | 照常处理，包含中断期间注册的实例。停止心跳的实例仍按租约移除 |
| 服务订阅 | 连接不断开，继续推送实例变化。中断期间也可以新建连接 |
| 配置监听 | 已有的连接不断开。新的连接返回 503，SDK 继续使用已经收到的内容，恢复后自动连上。本节点的副本可能比 SDK 已经收到的内容旧，不能用来通知变更 |
| 已有账号的访问 | 用副本中的账号和授权核对。副本中查不到的密码返回 503 |
| 发布配置、修改持久实例和控制台中的其他操作 | 返回 503，等数据库恢复后再操作 |

### 配置和账号的副本

- **副本最长使用 30 分钟。** 用 `Orbit__OutageReadMinutes` 调整，设为 0 则关闭本节的全部功能。节点重启后副本会丢失，数据库恢复前无法启动，所以中断期间不要重启仍在运行的节点。
- **副本可能不是最新的。** 节点每 3 秒核对一次配置和账号，中断前几秒发布的内容可能不在副本中。刚撤销的权限也可能在中断结束前继续有效。对权限撤销要求严格的环境，请关闭这项功能。
- **副本占用内存。** 正文总量超过 `Orbit__OutageCacheMb`（默认 64）时，超出的配置不会保留，日志会给出数量，`orbit_outage_copy_omitted` 也会大于 0。
- **负载均衡改用 `/health/read` 分配请求。** 数据库中断时 `/health` 返回 503，仍能工作的节点会被摘除。进程存活检查请用 `/health/live`，它不访问数据库，不会因为数据库中断而重启节点。

SDK 收到配置副本时会先询问其他节点，都只有副本时才使用。C# 应用可以从 `ConfigSnapshot.CapturedAt` 判断内容是否来自副本。

### 节点之间如何保持一致

中断期间没有数据库协调，各节点直接互相发送实例变化。因此节点之间必须能互相访问，地址由 [`Orbit__PeerAddress`](settings.md#监听与集群) 设置。

- **没有节点能访问数据库时才使用内存。** 只有一个节点断库时，它对注册和查询返回 503，SDK 自动改用其他节点。
- **须能联系上多数节点，并收齐它们的登记。** 三个节点可以停掉或断开一个。两个节点互相断开、但都能联系第三个节点时，由第三个节点继续处理。集群只有两个节点时，互相断开后双方都返回 503，避免各自登记不同的实例。只有一个节点的集群不受此限制。正常停止的节点会先通知其他节点，不再计入总数。
- **被隔离的节点很快停止响应。** 它几秒内收不到其他节点的消息，就对注册和查询返回 503。重新连通后自动补齐。
- **不会误删实例。** 节点无法确认收到了全部心跳时，不移除任何实例。
- **消息带有签名。** 密钥来自节点启动时随机生成并保存在数据库中的会话标识，其他程序无法伪造。内容不加密，节点之间经过不可信的网络时，请把 `Orbit__PeerAddress` 设为 HTTPS 地址。

平时每个节点每 30 秒检查一次能否访问其他节点。访问不了时，控制台显示告警“无法直接访问部分节点”，日志给出地址和原因。请在上线前处理，否则数据库中断时可能不能继续注册。

不需要这项功能时，把 `Orbit__OutageServices` 设为 `false`。此时中断期间只能读取配置，应用沿用已有的实例列表，中断时间不计入实例租约，恢复后服务列表不会突然变空。

## 检查节点与告警

```bash
base=http://127.0.0.1:8848
orbit_admin() { curl -fsS --max-time 5 -H "Authorization: Bearer $ORBIT_ADMIN_TOKEN" "$@"; }
curl -fsS --max-time 5 "$base/health"
orbit_admin "$base/api/v1/identity"
orbit_admin "$base/api/v1/alerts"
orbit_admin "$base/metrics"
```

`/health` 免登录，核对最近续约、本进程会话归属及数据库时间下的租约。存储检查有两秒取消预算，连接或锁等待的实际中止时刻取决于驱动。`orbit_ready` 是本进程最近一次续约的时效，不额外发查询。两个结果暂时不一致时，先以就绪接口为准。

### 持久实例探活

假设注册资料为 `public / DEFAULT_GROUP / orders`，可用区为 `east`，端点 `127.0.0.1:9080`。只在负责该端点的节点启动前设置以下变量。请先确认该业务应用确实提供了指定健康路径。

```bash
export Orbit__HealthChecks__0__Service=orders
export Orbit__HealthChecks__0__Zone=east
export Orbit__HealthChecks__0__Ip=127.0.0.1
export Orbit__HealthChecks__0__Port=9080
export Orbit__HealthChecks__0__Path=/ready
export Orbit__HealthChecks__0__IntervalMs=5000
export Orbit__HealthChecks__0__TimeoutMs=1500
export Orbit__HealthChecks__0__Failures=3
export Orbit__HealthChecks__0__Successes=2
```

只有已注册、已启用的持久实例参与检查。HTTP 2xx 算成功，重定向不会被跟随。没有 HTTP 接口的程序可以[检查 TCP 端口或登录 MySQL](settings.md#持久实例主动探活)。连续失败三次后，健康标记变为 false，`availableOnly=true` 的查询会排除它。连续成功两次恢复，审计分别记录 `instance.unhealthy`、`instance.recovered`，操作者为 `system:health`。临时实例仍由客户端心跳维持。只有一个节点配置了某个目标时，它停机后没有节点继续检查，因此建议至少在两个节点上配置相同的目标。

### Prometheus 与请求跟踪

把 [orbit.rules.yml](../deploy/prometheus/orbit.rules.yml) 复制到 Prometheus 的规则目录。在现有配置中合并下面的段落。例中采集进程与 Orbit 在同一主机，使用受限文件注入管理员密码，远端采集请改用实际 HTTPS 地址。管理员密码还能用来修改业务数据，需限制读取范围。

```yaml
rule_files:
  - /etc/prometheus/rules/orbit.rules.yml
scrape_configs:
  - job_name: orbit
    scrape_interval: 15s
    authorization:
      type: Bearer
      credentials_file: /etc/prometheus/secrets/orbit
    static_configs:
      - targets: ["127.0.0.1:8848", "127.0.0.1:8849"]
```

| 想确认的情况 | 观察方法 |
| --- | --- |
| 数据库连接变慢还是整个事务变慢 | 比较 `orbit_connection_seconds` 与 `orbit_database_seconds` 直方图。前者包含打开连接和等待连接池的时间 |
| 发布冲突与请求失败 | 对 `orbit_conflicts_total`、`orbit_server_errors_total`、`orbit_requests_total` 使用 `rate` |
| 节点续约、探活或快照异常 | 查看 `orbit_renewal_failures_total`、`orbit_probe_failure_total`、`orbit_backup_failure_total` 和 `orbit_alerts` |
| 是否有人反复尝试登录 | 对 `orbit_login_failures_total` 使用 `rate`，日志中的“登录失败”记录来源地址。密码可能被误填为用户名，因此不记录用户名 |
| 数据库中断时能否继续注册 | `orbit_unreachable_peers` 平时应为 0，大于 0 表示访问不了部分节点。中断期间 `orbit_outage_registry_serving` 为 1 表示正在用内存登记，`orbit_outage_registry_unsaved` 是等待写回的实例数。`orbit_outage_registry_rejected_total` 是无法写回的变更数，应用会重新注册 |
| 是否正在用副本响应配置读取 | 查看 `orbit_outage_reads_total` 和告警 `outage`。`orbit_outage_copy_age_seconds` 是距上次核对的秒数，正常时只有几秒 |
| 有多少读取由节点内存响应 | 比较 `orbit_read_cache_hits_total` 与 `orbit_read_cache_misses_total` 的 `rate`。`orbit_read_cache_items` 和 `orbit_read_cache_bytes` 是当前保留的项数和估算的占用 |
| 有没有应用崩溃 | `orbit_instance_disconnects_total` 是[断线后移除](discovery.md#进程崩溃后立即移除)的实例数，`orbit_instance_connections` 是正在保持的实例连接数。只统计开启了断线移除的应用 |
| 推送是否及时 | 用 `orbit_push_seconds` 直方图计算分位数，见[推送监控](#推送监控) |
| 推送是否送达 | 比较 `orbit_push_failures_total` 与 `orbit_pushes_total` 的 `rate` |
| 有多少客户端在线 | `orbit_push_connections`，节点之间差距很大时检查负载均衡 |
| 长轮询的等待时间 | `orbit_watch_seconds`，包含没有变更时的正常等待，不能用来判断推送快慢 |

### 推送监控

这组指标都带 `kind` 标签，取值为 `config`（配置）或 `service`（服务实例）。

| 指标 | 含义 |
| --- | --- |
| `orbit_push_connections` | 当前打开的推送连接和正在等待的长轮询 |
| `orbit_pushes_total` | 已经写出的推送，包括连接后的第一份内容，不包括心跳 |
| `orbit_push_failures_total` | 没有写完就超时或断开的推送。客户端重连后会收到最新内容 |
| `orbit_push_bytes_total` | 推送连接写出的字节数，不包括长轮询和心跳 |
| `orbit_push_seconds` | 从变更提交到写出推送的时间 |

下面的查询给出每类推送的 P95 延迟，以及推送的失败率。

```promql
histogram_quantile(0.95, sum by (kind, le) (rate(orbit_push_seconds_bucket[5m])))
sum by (kind) (rate(orbit_push_failures_total[5m])) / sum by (kind) (rate(orbit_pushes_total[5m]) + rate(orbit_push_failures_total[5m]))
```

- **起点是提交时间。** 其他节点提交的变更也会计入，时间由数据库时钟推算，不受各节点系统时间影响。实例失联从租约到期算起。
- **终点是节点写出推送。** 不包括网络传输，以及客户端处理和应用生效的时间。
- **正常情况下不到半秒。** 其他节点每 0.4 秒检查一次变更。没有使用增量推送的客户端订阅很大的服务时，会合并最多 5 秒内的变化，延迟相应增加。
- **第一份内容不计入延迟。** 长轮询在两次请求之间发生的变更会立即返回，也不计入延迟。

告警规则覆盖抓取失败、续约异常、持续告警、数据库延迟、推送失败和推送延迟。阈值是示例，通知接收人和路由由自己的 Alertmanager 配置。告警和计数保存在进程内，重启后从头统计，长期趋势由采集端保留。

请求支持 W3C `traceparent`，响应返回 `X-Trace-Id`。将 `Logging__LogLevel__Orbit.Http.RequestBoundary` 设为 `Debug` 可记录跟踪号、路由模板、状态、耗时、账号和来源 IP，也可以[不重启就打开](#不重启修改设置)。需要数据库子跨度时，在部署的 .NET 跟踪采集器中订阅名为 `Orbit` 的 ActivitySource。仓库不内置跟踪存储。

## 限制节点的流量

某个应用循环查询，或大量客户端同时重连时，一个节点可能被请求占满，影响其他应用。可以为每个节点设置[流量上限](settings.md#流量上限)，默认不限。

1. **先统计。** 设置 `Orbit__Limits__Mode=Observe` 和各项上限，此时不会拒绝请求。上限可以从高峰期实际值的 2 倍开始。推送连接数看 `orbit_push_connections`，单机能承受的数值见[性能测试](performance.md)。
2. **观察。** 运行几天，包含一次发布和一次节点重启。`orbit_limited_total{action="observed"}` 在正常情况下应当不增加，增加时调高对应的上限。
3. **再拒绝。** 改为 `Orbit__Limits__Mode=Enforce`，逐个重启节点。以上三步也可以[不重启完成](#不重启修改设置)。

超出上限的请求返回 429 和错误码 `rate_limited`，响应头 `Retry-After` 给出建议等待的秒数。请求没有执行，各语言的 SDK 会立即改用其他节点。全部节点都限流时，订阅和续约在后台重试，单次调用向应用报告 429。

- **心跳和注销不受限制。** 因此节点繁忙时不会误删实例，应用也能正常下线。
- **留出余量。** 一个节点停机后，它的连接和请求会转到其他节点。三个节点时，每个节点的上限至少为平时的 1.5 倍。
- **来源 IP。** 请求经过负载均衡时，请先[登记可信代理](#通过-https-反向代理访问)，否则所有应用会算作同一个来源。容器经过地址转换访问时也会共用一个来源 IP。

`orbit_limited_total` 的 `kind` 标签说明触发了哪一项上限，`action` 为 `observed`（只统计）或 `rejected`（已拒绝）。节点每 30 秒把超出的次数和最主要的来源写入一条警告日志，拒绝请求期间控制台显示入口告警。

| `kind` | 对应的上限 |
| --- | --- |
| `reads`、`registrations`、`management` | 三类请求的每秒次数 |
| `ip_requests` | `RequestsPerIpPerSecond` |
| `connections`、`ip_connections` | `Connections` 和 `ConnectionsPerIp` |

## 不重启修改设置

排查问题时临时打开调试日志、流量突增时立即限流，都不需要重启节点。从 0.0.7 起可用，仅管理员可以操作。在控制台 **集群节点** 点击 **运行设置**，或运行下方命令。

| 字段 | 可以修改的内容 |
| --- | --- |
| `logLevels` | 各日志类别的级别，可填 `Debug`、`Information`、`Warning`、`Error`。类别 `Orbit` 表示本程序，`Default` 表示全部 |
| `logMinutes` | 日志级别保持多少分钟，到期后自动恢复。调试日志较多，建议填写 |
| `limits` | [流量上限](#限制节点的流量)，整体替换启动时的上限 |
| `disconnectGraceMs` | [连接断开后移除实例](discovery.md#进程崩溃后立即移除)的等待时间，0 表示不提前移除。请对全部节点设置相同的值 |
| `healthChecks` | `false` 暂停[持久实例探活](#持久实例探活)，实例保持原来的状态 |
| `readCache` | `false` 暂停用内存响应读取，全部读取数据库 |

打开一个节点的调试日志，30 分钟后自动恢复：

```bash
orbit_admin -X PUT -H 'Content-Type: application/json' \
  -d '{"nodeId":"orders-02","logLevels":{"Orbit":"Debug"},"logMinutes":30}' "$base/api/v1/runtime-settings"
```

调试日志为每个请求写一行，包含跟踪号、路由、状态、耗时、账号和来源 IP，不包含正文、查询参数和密码。

对全部节点立即限流，不填写 `nodeId`：

```bash
orbit_admin -X PUT -H 'Content-Type: application/json' \
  -d '{"limits":{"mode":"Enforce","readsPerSecond":2000,"connectionsPerIp":200}}' "$base/api/v1/runtime-settings"
```

查看各节点是否已经生效，以及恢复启动设置：

```bash
orbit_admin "$base/api/v1/runtime-settings"
orbit_admin -X DELETE "$base/api/v1/runtime-settings?nodeId=orders-02"
orbit_admin -X DELETE "$base/api/v1/runtime-settings"
```

- **几秒内生效。** 节点在下一次续约时取得修改，默认约 2 秒。`applied` 为 `true` 表示已经生效，节点离线或版本低于 0.0.7 时为空。
- **整体替换。** 每次保存都替换同一范围的全部内容，没有填写的项恢复为启动设置。只想修改一项时，先读取再把其他项一起提交。控制台会自动处理。
- **单个节点优先。** 同一项既对全部节点设置，又对单个节点设置时，使用单个节点的值。
- **重启后仍然有效。** 设置保存在数据库中，节点在受理请求之前就会读取。长期使用的值仍建议写入启动设置。
- **改错了能改回来。** 修改和恢复运行设置的请求不受流量上限影响。
- **日志类别越具体越优先。** 启动时为 `Orbit.Http.RequestBoundary` 设置过级别时，修改 `Orbit` 不影响它。
- **断库期间不能修改。** 已经生效的设置继续使用。

修改和恢复都会写入审计，动作为 `runtime.change` 和 `runtime.reset`。`Trace` 级别可能写出连接中的原始数据，只能在启动设置中使用。数据库连接、监听地址、租约和密钥等其他设置仍然需要重启。

## 迁移长连接

应用与 Orbit 之间的订阅是长连接，不会自己换节点。直接停止节点时，这些连接同时断开，客户端在几秒内重连到其他节点。重启过的节点又会长时间空闲。以下三种做法从 0.0.7 起可用。

**停止时自动迁移。** 设置 `Orbit__DrainSeconds`，例如 15。节点收到停止信号后继续监听端口，就绪检查返回 503，并分批请客户端改连其他节点，等满时长后才退出。这段时间还让负载均衡有机会发现节点不再就绪，所以应长于它的检查间隔乘以失败次数。停止方式的等待时间要比它多 10 秒以上，例如 Docker Compose 的 `stop_grace_period` 或 Kubernetes 的 `terminationGracePeriodSeconds`。

**停机之前手动迁出。** 在控制台 **集群节点** 点击 **迁出连接**，或运行下方命令。节点在几秒内开始迁移，不再接收新的长连接，普通请求照常处理。列表中的长连接数降到 0 后再停止节点。重启后节点自动恢复接收，也可以把 `draining` 改为 `false` 取消。

```bash
orbit_admin -H 'Content-Type: application/json' \
  -d '{"nodeId":"orders-02","draining":true}' "$base/api/v1/nodes/drain"
```

**平衡各节点的连接数。** 逐个重启之后，最后启动的节点几乎没有连接。点击 **平衡连接**，或运行下方命令，连接数高于平均值的节点会请多余的客户端改连其他节点。

```bash
orbit_admin -H 'Content-Type: application/json' -d '{}' "$base/api/v1/nodes/balance"
```

- 每秒最多迁移约 500 条，避免其他节点同时处理大量重连。停机时限不够时会加快。
- 客户端需要填写多个节点地址，或通过负载均衡访问。只填写一个节点地址的客户端无法迁移，会一直重试到节点恢复。
- OrbitHub.Client 0.0.3 和同期的其他 SDK 在 0.2 秒内改连。旧版本不认识迁移通知，约 1 秒后被断开，再按断线重连。两种情况都保留原来的实例列表，不会漏掉变更。
- 长轮询不迁移，最长 30 秒后自然结束，下一次请求会换到其他节点。
- 没有其他在线节点时不能迁出，返回 409 和 `node_not_movable`。迁出期间其他节点全部离线时，节点会先恢复接收。
- 指标 `orbit_draining` 为 1 表示正在迁出，`orbit_push_connections` 是剩余的连接数。

## 设置数据库连接池

PostgreSQL 和 MySQL 的驱动默认允许每个 Orbit 节点最多打开 100 个连接。PostgreSQL 默认总共只接受 100 个，MySQL 默认 151 个。节点增多或请求集中到来时，数据库会拒绝新连接，请求返回 503 和 `storage_unavailable`。心跳持续失败超过实例的过期时间后，实例会被移除。

在连接字符串末尾用 `Maximum Pool Size` 限制每个节点的连接数，使所有节点的合计低于数据库上限，并为备份、监控和人工登录留出余量。例如三个节点共用默认的 PostgreSQL 时，每个节点设为 30。

```text
Host=db.example.internal;Port=5432;Database=orbit;Username=orbit;Password=...;Maximum Pool Size=30
```

连接用完后，后续请求会在节点内排队，所以较小的连接池通常不会影响吞吐量。[压测](performance.md#千级实例压测)中，一个节点只用 20 个连接也能支撑 5000 个实例。如果 `orbit_connection_seconds` 持续升高，再同时提高连接池和数据库上限。

## 数据库主备自动切换

Orbit 的所有节点共用一个数据库。数据库中断时，节点[用内存继续工作](#数据库中断时继续工作)，但不能发布配置，默认最长维持 30 分钟。增加 Orbit 节点不能避免这种中断，生产环境需要让数据库自动切换。

三种数据库的做法不同。下面是 PostgreSQL 的方案，已经在 PostgreSQL 16 上[验证](performance.md#断电与断网实测)。其他数据库见 [MySQL](#mysql-主备切换) 和 [SQL Server](#sql-server-主备切换)。

1. 用 [Patroni](https://patroni.readthedocs.io/) 管理两台 PostgreSQL，开启 `synchronous_mode`。这样切换时不会丢失已经确认的写入。
2. 准备三个 etcd 成员，分布在三个位置。只有两个机房时，把第三个成员放在另一处，否则含多数成员的机房断网后，另一个机房无法选出主库。
3. 在每个 Orbit 节点旁边运行一个 HAProxy，由它找到当前的主库。Orbit 只连接本机的 HAProxy。

HAProxy 每 2 秒通过 Patroni 的 8008 端口询问谁是主库，切换后立即断开旧主库的连接。

```text
defaults
  mode tcp
  timeout connect 3s
  timeout check 2s
  timeout client 30m
  timeout server 30m

listen orbit-database
  bind 127.0.0.1:5000
  option httpchk GET /primary
  http-check expect status 200
  default-server inter 2s fall 2 rise 1 on-marked-down shutdown-sessions
  server db1 10.0.1.10:5432 check port 8008
  server db2 10.0.2.10:5432 check port 8008
```

Orbit 的连接字符串指向 HAProxy，并缩短连接超时。

```text
Host=127.0.0.1;Port=5000;Database=orbit;Username=orbit;Password=...;Maximum Pool Size=30;Timeout=3;Tcp Keepalive=true;Tcp Keepalive Time=5;Tcp Keepalive Interval=2
```

Patroni 默认约 30 秒后才更换主库。测试使用 `ttl: 20`、`loop_wait: 5`、`retry_timeout: 5`，写入约 23 秒后恢复。时间再短，网络抖动时更容易误切换。

不要只在连接字符串里写 `Host=db1,db2;Target Session Attributes=primary`。这种写法能够切换，但旧主库断电没有响应时，驱动会反复尝试连接它。旧主库修好之前，请求每隔几秒到半分钟就停顿一次，默认每次约 15 秒，设置 `Timeout=3` 后约 3 秒。

### MySQL 主备切换

下面的方案已经在 MySQL 8.4 上[验证](performance.md#mysql-与-sql-server-主备切换)，主库断电后约 22 秒恢复写入。

1. 用 [InnoDB Cluster](https://dev.mysql.com/doc/mysql-shell/8.4/en/mysql-innodb-cluster.html) 管理三台 MySQL，使用默认的单主模式。
2. 创建集群时指定 XCOM 通信方式，并放行三台数据库之间的 33061 端口。默认的方式在主库失去响应时可能无法选出新主库，测试中等待 60 秒仍没有恢复。
3. 在每个 Orbit 节点旁边运行一个 [MySQL Router](https://dev.mysql.com/doc/mysql-router/8.4/en/)，版本不低于数据库。8.0 版的 Router 找不到 8.4 的主库。

```js
// 在 MySQL Shell 中创建集群
dba.createCluster('orbit', { communicationStack: 'XCOM' })
```

```bash
mysqlrouter --bootstrap root@db1.example.internal:3306 --directory /opt/orbit-router --user mysqlrouter
```

Orbit 连接 Router 的读写端口，并缩短连接超时。

```text
Server=127.0.0.1;Port=6446;Database=orbit;User ID=orbit;Password=...;Maximum Pool Size=30;Connection Timeout=3;Keepalive=5
```

不要用 HAProxy 逐台询问谁是主库。失去响应的主库恢复后，约 1 秒内仍认为自己是主库，应用会读到旧配置。Router 会核对整个集群的状态，同样的测试中没有读到旧配置。

计划内更换主库最快不到 1 秒。旧主库要等正在执行的写入结束，写入正好互相等待时会停顿约 15 秒，发布频繁时更容易遇到。把数据库的 `innodb_lock_wait_timeout` 调小可以缩短，例如设为 10 时约停顿 10 秒。

### SQL Server 主备切换

在 SQL Server 2022 上[验证](performance.md#mysql-与-sql-server-主备切换)过由 Pacemaker 自动切换 Always On 同步副本。主库断电后约 12 秒恢复写入，计划内更换主库停顿 2 到 3 秒，已确认的写入没有丢失。测试使用自己编写的资源脚本，不是微软的 `mssql-server-ha`。Windows 故障转移群集没有验证。上线前请用自己的方案演练，并检查以下几点：

- **开启隔离。** 主库失去响应时，集群管理软件应先强制关闭它，再提升副本，否则可能同时有两台主库。
- **至少三台参与表决。** 只有两台数据库时，再加一台只存放配置的副本（configuration-only replica）。
- **使用同步提交。** 异步提交的副本在切换时会丢失最后几次写入。
- **只提升已经同步的副本。** `is_failover_ready` 为 1 时才能提升。强制提升没有同步的副本会丢失数据。
- **由集群管理软件决定谁是主库。** 旧主库恢复后仍认为自己是主库，应先降级为副本并恢复同步，再允许 Orbit 连接。
- **缩短连接超时。** 在连接字符串中设置 `Connect Timeout=3`。

### Orbit 节点与数据库的距离

使用 PostgreSQL 时，Orbit 处理一次心跳或注册要与数据库往返 2 次，发布一个配置往返 3 次，其他数据库更多，所以节点应与主库在同一地区。往返 31 毫秒时，一次心跳需要 0.1 到 0.2 秒，100 个实例同时注册约需 0.5 秒，[实测数据](performance.md#节点与数据库的距离)列出了不同距离的结果。各城市相距较远时，每个城市部署独立的集群更合适。

## 退役和调整租约

退役节点前先[迁出长连接](#迁移长连接)，并从负载均衡移除，等待请求结束后正常停机。异常停止时，等待该节点自己的 `NodeTimeoutMs` 到期。用管理员在 **集群节点** 退役离线成员，或运行下方命令。响应 204 表示记录已移除，409 表示节点仍在线。退役保留历史审计，不会禁止同名进程将来重新入群。

节点崩溃后可以立即用原名重启，不需要退役。新进程会等旧租约到期后接管，默认最多约 10 秒，期间尚未监听端口，就绪检查不通过。日志出现“上次运行没有正常退出”属于正常现象。

```bash
orbit_admin -X DELETE "$base/api/v1/nodes?nodeId=orders-02"
```

变更业务实例租期需要维护窗口。先停目标集群所有服务端节点，切断旧进程的自动重启，确认临时实例能重新注册。对相同目标库和集群运行一次维护命令。

```bash
export Orbit__UnhealthyAfterMs=20000 Orbit__ExpireAfterMs=45000
Orbit__Recovery__Action=lease dotnet Orbit.dll
```

命令拒绝仍有在线节点的集群。策略实际变化时清除原节点会话和临时实例，保留持久实例并记录 `cluster.lease`。所有节点改用相同参数后再启动。

## 根据现象处理

下表针对服务端节点。应用接入、配置和登录的问题见[故障排查](troubleshooting.md)。

| 现象 | 先核对 | 操作 |
| --- | --- | --- |
| 启动时反复提示暂时无法连接数据库 | 数据库是否已启动、地址和端口、防火墙。SQL Server 另查库名 | 数据库就绪后自动继续。约一分钟后仍连不上会退出，修正后重新启动 |
| 节点启动即退出 | 数据库账号、密码和证书、节点名与运行中的节点重复、运行模式、列类型、迁移版本、备库角色 | 先定位同名节点或数据库版本，避免手工删表。备库需按切主步骤操作 |
| 401 或 403 | 账号是否仍有效、目标集群、命名空间、资源授权、请求来源 | 核对控制台登录身份和授权版本。应用核对账号名和密码 |
| 409 | `expectedRevision`、`expectedState`、审批或灰度状态、目标集群发布策略 | 重新读取并对比，确认变更后再提交。批量导入省略版本只允许新建 |
| 服务的部分实例不健康，仍被返回 | 响应中的 `protected` 是否为 true，服务的[保护阈值](api.md#保护阈值) | 先查明实例为何同时不健康。确认实例确实不可用时停用它们，或把阈值改为 0 |
| 就绪返回 503 | 主库读写能力、[连接数上限](#设置数据库连接池)、节点时钟、会话是否已被替换 | 暂停向故障节点分流。恢复后用身份和读写请求验证 |
| 有健康实例却发现不到 | 命名空间、分组、可用区、授权、启用开关和权重 | 对比带和不带 `availableOnly` 的结果。健康但权重为 0 的实例不能接流量 |
| 新部署无法打开历史 | 旧密钥是否仍在密钥环、集群标识是否改变 | 补齐旧密钥后重试。先在隔离副本上按[发布手册](releases.md)验证轮换 |

每个配置键保留最近 30 次变更，删除标记占一条。审计按目标集群清理 30 天之前的记录。发布申请没有自动归档，需单独监测表体积。历史和审计都有保留上限，长期归档另行安排。
