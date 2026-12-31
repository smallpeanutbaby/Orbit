# 故障排查

**简体中文** · [English](troubleshooting.en.md)

[运行手册](operations.md) · [错误码](errors.md) · [服务端参数](settings.md) · [核心概念](concepts.md)

按现象找到对应的一节。每一节先说怎样确认原因，再说怎样处理。下面的命令假设服务端在 `http://127.0.0.1:8848`。先在同一个终端中设置账号和密码：

```bash
auth="用户名:密码"
```

使用管理员账号时，用户名是 `admin`，密码的位置见[忘记管理员密码](#忘记管理员密码)。

## 先做三项检查

```bash
base=http://127.0.0.1:8848
curl -sS -w '\n%{http_code}\n' "$base/health/live"
curl -sS -w '\n%{http_code}\n' "$base/health"
curl -sS -w '\n%{http_code}\n' "$base/health/read"
```

| `/health/live` | `/health` | `/health/read` | 含义 |
| --- | --- | --- | --- |
| 200 | 200 | 200 | 服务端正常。继续检查地址、命名空间和权限 |
| 200 | 503 | 200，`DEGRADED` | 数据库不可用，正在[从内存返回配置](operations.md#数据库中断时继续读取配置)。先恢复数据库 |
| 200 | 503 | 503 | 数据库不可用，也没有可用的副本，或者节点还没有完成启动 |
| 连接失败 | 连接失败 | 连接失败 | 进程没有运行，或者地址、端口、防火墙不对。查看服务端日志 |

接口返回错误时，响应中的 `code` 说明原因，可以在[错误码](errors.md)中查到处理方法。

## 服务端无法启动

启动失败时，日志里的第一条异常就是原因。

| 日志中的提示 | 处理 |
| --- | --- |
| `监听地址不符合要求` | 默认只能监听本机。对外提供服务须设置 `Orbit__AllowRemote=true` |
| `使用外部数据库时必须设置 Orbit__AdminToken` | 设置至少 24 位的随机密码，可以用 `openssl rand -hex 32` 生成。同一集群的各节点使用相同的值 |
| `Orbit__AllowAnonymous=true 只能用于本机访问` | 关闭认证后不能对外提供服务。去掉 `Orbit__AllowAnonymous`，用账号和密码访问 |
| `同一集群内已有同名在线节点` | 换一个 `Orbit__NodeId`，或先停止另一个同名节点 |
| `上次运行没有正常退出` | 不是故障。节点会等旧租约到期后继续启动，最多约 10 秒 |
| `server.lock` 被其他进程使用 | 另一个进程正在使用同一个 SQLite 目录。停止它，或换一个目录 |
| `请设置 Orbit__ConnectionString` | 使用外部数据库时必须提供连接字符串 |
| `入群时检测到租约策略发生变化` | 同一集群的租约时间必须一致。核对各节点的 `Orbit__UnhealthyAfterMs` 和 `Orbit__ExpireAfterMs` |
| `缺少配置正文密钥` 或 `已有加密配置` | 数据库中有加密的配置，请提供原来的 `Orbit__ConfigKeys` |
| `数据库版本高于当前服务` | 数据库已被新版本升级，不能再用旧版本打开。换回新版本 |
| 反复提示暂时无法连接数据库 | 数据库就绪后会自动继续，约一分钟后仍连不上会退出。Orbit 在容器中运行时，数据库地址不能写 `127.0.0.1`，见[Docker 使用外部数据库](deployment.md#docker-使用外部数据库) |
| 数据库返回的其他错误 | 见 [SQLite](sqlite.md#常见问题)、[PostgreSQL](postgresql.md#常见问题)、[MySQL](mysql.md#常见问题)和 [SQL Server](sqlserver.md) |

## 登录和权限

**返回 401。** 请求没有提供账号和密码，或者账号、密码不正确，密码已被撤销，账号已停用。响应中的 `detail` 会区分没有提供和不正确这两种情况。账号名和密码须属于同一个账号。修改账号后，原来的会话会立即失效，重新登录即可。

**升级后应用全部返回 401。** 从 0.0.3 开始默认启用认证，见[升级说明](upgrade.md#003)。

**返回 403。** 查看响应中的 `code`：

| `code` | 处理 |
| --- | --- |
| `permission_denied` | 账号没有这项资源的权限。核对命名空间、分组和读写权限，见[如何填写授权](identity.md#如何填写授权) |
| `local_access_only` | 服务端只接受本机请求，需要设置 `Orbit__AllowRemote` |
| `proxy_not_trusted` | 通过 HTTPS 代理访问，但没有[登记可信代理](operations.md#通过-https-反向代理访问) |
| `cross_site_request` | 请求来自其他网站，或使用 Cookie 调用接口。程序请改用账号和密码 |

**控制台反复要求登录。** 负载均衡把请求分到了不同的节点，而各节点的登录密钥不同。让各节点共享 `Orbit__KeyDirectory`，或开启会话保持。

### 忘记管理员密码

设置过 `Orbit__AdminToken` 时，它的值就是密码。没有设置时，密码保存在数据目录的 `admin-password` 文件中，从源码运行时是 `src/Orbit/data/admin-password`，在容器中是 `/var/lib/orbit/data/admin-password`。需要更换时，删除这个文件再重启，新密码会显示在启动日志里。

## 服务发现

先看全部实例，再看可用实例，差别就是原因：

```bash
curl -sS -u "$auth" "$base/api/v1/services/instances?service=orders"
curl -sS -u "$auth" "$base/api/v1/services/instances?service=orders&availableOnly=true"
```

| 现象 | 原因和处理 |
| --- | --- |
| 两条都为空 | 命名空间或分组不一致，或者应用没有注册成功。查看应用日志，并在控制台切换命名空间查找 |
| 只有第一条有结果 | 实例已停用、不健康或权重为 0。看响应中的 `enabled`、`healthy` 和 `weight` |
| 有实例，但连不上 | 注册的地址其他机器访问不到，见下文 |
| 不健康的实例仍被返回 | 响应中的 `protected` 为 true，说明[保护阈值](discovery.md#防止少数实例被压垮)正在生效 |
| 实例反复上线和下线 | 应用续约不稳定。检查网络、应用是否长时间停顿，以及服务端的 503 |

**注册的地址是 `127.0.0.1`。** 没有指定 IP 时，注册的是本机连接 Orbit 时使用的地址。把应用的 `Endpoints` 改为其他机器也能访问的地址，或在注册时明确填写 `ip`。应用自身也要监听对外的网卡，不能只监听 `localhost`。

**应用重启后，过了一会儿才出现。** 应用被强制结束时没有注销，SDK 会等旧租约到期后再注册，最多约 30 秒。正常退出没有这段等待。

## 配置

先确认服务端返回的内容，再检查应用：

```bash
curl -sS -u "$auth" "$base/api/v1/configs?key=orders.json"
```

**服务端返回 404。** 核对键、命名空间和分组。键区分大小写。

**服务端是新内容，应用仍是旧内容。** 依次检查：

1. 是否正在灰度。没有设置 `ClientId` 和 `Labels` 的应用只读取正式版，全量发布后才会更新。
2. .NET 应用是否使用 `IOptionsMonitor<T>` 或 `IOptionsSnapshot<T>`。`IOptions<T>` 首次读取后不再变化。
3. 应用日志中是否有解析错误。内容的类型不对时，应用会保留原来的值。
4. 控制台的“订阅者”中是否有这个应用。没有说明它没有监听，或连接了其他服务端。

**灰度没有命中预期的机器。** 按比例灰度由客户端标识决定，数量少时与比例会有偏差。需要准确指定时，使用[指定 IP 或标签](releases.md#指定-ip-或标签)。经过代理时，IP 是否正确取决于[可信代理设置](operations.md#通过-https-反向代理访问)。

**发布返回 409。** `config_changed` 表示别人已经先修改过，重新读取后再提交。`approval_required` 表示开启了审批，需要提交[发布申请](releases.md#版本和审批规则)。

**应用启动失败，提示配置不存在。** `AddConfig` 默认要求配置存在。先发布配置，或传入 `optional: true`。

**同一个值在环境变量和 Orbit 中都有。** 后添加的来源优先，所以默认使用 Orbit 的值。需要让环境变量优先时，在 `AddConfig` 之后再调用一次 `builder.Configuration.AddEnvironmentVariables()`。

## 请求变慢或返回 503

| 可能的原因 | 怎样确认 | 处理 |
| --- | --- | --- |
| 数据库连接不够 | `/metrics` 中的 `orbit_connection_seconds` 升高，日志出现连接超时 | [调整连接池](operations.md#设置数据库连接池)，或提高数据库的连接上限 |
| 数据库变慢 | `orbit_database_seconds` 升高 | 检查数据库的负载、磁盘和锁等待 |
| 节点离数据库太远 | 注册和发布慢，数据库本身不慢 | 把节点放在主库所在的地区，见[节点与数据库的距离](operations.md#orbit-节点与数据库的距离) |
| SQLite 写入排队 | 实例数接近几千个，发布和注册变慢，读取正常 | [换用外部数据库](databases.md#更换数据库) |
| 代理缓冲了响应 | 直接连接节点正常，经过代理后订阅收不到更新 | 关闭代理的响应缓冲，并把空闲超时设为 60 秒以上 |

SDK 遇到 503 时，会让读取和心跳自动换用其他节点。发布等写入不会自动重试，避免重复执行，重新提交前先核对是否已经生效。偶尔出现一次不需要处理，持续出现时按上表检查。

## 节点

**控制台中有离线的旧节点。** 节点名每次启动都不同时会累积。设置固定的 `Orbit__NodeId`，并[退役](operations.md#退役和调整租约)不再使用的节点。

**节点反复离线又上线。** 检查节点与数据库之间的网络，以及数据库是否响应过慢。节点超过 10 秒没有续约就会显示离线。

**单机模式重启后服务列表变空。** 这是正常的，SQLite 单机模式会清空临时实例，应用会在几秒内重新注册。

## 需要帮助时

提交 [Issue](https://github.com/smallpeanutbaby/Orbit/issues) 时，请附上 Orbit 的版本、数据库种类、部署方式、复现步骤，以及从启动开始的服务端日志。提交前删除日志中的密码、连接字符串和内部地址。
