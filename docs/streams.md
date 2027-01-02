# 实时订阅与监听

**简体中文** · [English](streams.en.md)

[控制台](console.md) · [应用中心](applications.md) · [C# 客户端](client.md) · [HTTP 契约](openapi.yaml)

需要观察某个服务的可用地址或单个配置的当前版本时，使用 Server-Sent Events（SSE）。连接建立后，服务端立即发送当前视图，之后仅在视图变化时推送。服务订阅可以选择每次接收完整列表，或只接收有变化的实例。多个配置键也可共用现有的批量长轮询接口。

![订阅与监听页按服务查询在线客户端](images/subscriptions.png)

## 在本机观察一次变更

按[首页](../README.md)启动服务端，在仓库根目录另开一个终端执行下面的命令。加上 `-N` 防止 curl 缓冲事件。示例使用管理员账号。其他账号需要有相应的读取或写入权限，目录查询只对管理员开放。

```bash
auth="admin:$(cat src/Orbit/data/admin-password)"
curl -fsSN -u "$auth" 'http://127.0.0.1:8848/api/v1/configs/stream?key=checkout&appId=shop-web&clientId=web-01'
```

若配置尚不存在，第一帧中 `revision` 为 0，`deleted` 为 true。保持窗口开启，使用另一个终端查看订阅目录，然后创建配置。

```bash
api=http://127.0.0.1:8848/api/v1
auth="admin:$(cat src/Orbit/data/admin-password)"
curl -fsS -u "$auth" "$api/subscriptions?kind=config&appId=shop-web"
curl -fsS -u "$auth" -X PUT "$api/configs" -H 'Content-Type: application/json' \
  -d '{"key":"checkout","expectedRevision":0,"content":"enabled"}'
```

首个窗口收到 `event: config`，数据含 `namespaceId`、`group`、`key`、`revision`、`deleted`。配置正文需再用相同的 `clientId` 查询，防止读取了不同的灰度版本。按 Ctrl+C 结束，重新查看目录，该订阅会消失。演示结束后可在控制台删除刚才创建的配置。

服务订阅可另开一个窗口观察。向 Orbit 登记、启停或注销 `orders` 的实例后，对比首帧和变更帧的 `items`。

```bash
auth="admin:$(cat src/Orbit/data/admin-password)"
curl -fsSN -u "$auth" 'http://127.0.0.1:8848/api/v1/services/stream?service=orders&appId=shop-web&availableOnly=true'
```

## 只接收变化的实例

默认情况下，每次变化都推送完整的实例列表。实例或订阅者较多时，加上 `incremental=true` 只接收变化的部分。C# SDK 已默认使用，无须设置。

```bash
auth="admin:$(cat src/Orbit/data/admin-password)"
curl -fsSN -u "$auth" 'http://127.0.0.1:8848/api/v1/services/stream?service=orders&availableOnly=true&incremental=true'
```

每条连接的首个事件仍是 `service`，带有完整列表。之后的变化用 `service-changes` 推送。

```text
event: service-changes
data: {"service":"orders","updated":[{"zone":"east","ip":"10.0.0.8","port":8080,"stateTag":"..."}],"removed":[{"zone":"east","ip":"10.0.0.3","port":8080}],"total":12}
```

自行实现客户端时按以下规则处理。

1. 收到 `service` 时，用其中的 `items` 替换整份本地列表。变化的实例过半时，服务端也会推送完整列表。
2. 收到 `service-changes` 时，先按 `zone`、`ip` 和 `port` 删除 `removed` 中的实例，再用 `updated` 新增或覆盖。`updated` 中每个实例的字段与完整列表相同，上例省略了一部分。
3. 本地实例数应等于 `total`。不相等时断开重连，重新取得完整列表。
4. 断线后丢弃本地列表，不要把新连接的增量应用到旧列表。

不再满足 `zones` 或 `availableOnly` 的实例也会出现在 `removed` 中。普通心跳不推送，所以没有变化的实例会保留较早的 `lastBeat`。

## 按模式订阅一批服务或配置

服务和配置的数量经常变化时，用 `pattern` 代替单个名称。之后新注册的服务、新创建的配置会自动加入，不必重新订阅。需要服务端 0.0.6 或更高版本。

```bash
auth="admin:$(cat src/Orbit/data/admin-password)"
curl -fsSN -u "$auth" 'http://127.0.0.1:8848/api/v1/services/stream?pattern=order-*&availableOnly=true&incremental=true'
```

```bash
auth="admin:$(cat src/Orbit/data/admin-password)"
curl -fsSN -u "$auth" 'http://127.0.0.1:8848/api/v1/configs/stream?pattern=app-*.json'
```

`*` 匹配任意长度的字符，可以出现在任何位置和多次使用，其余字符区分大小写。只写 `*` 表示分组内的全部。命名空间和分组不能使用 `*`。

| 事件 | 何时出现 | 内容 |
| --- | --- | --- |
| `service`、`service-changes` | 每个匹配的服务各一个，之后只发送有变化的服务 | 与订阅单个服务相同，用 `service` 字段区分 |
| `services` | 首次发送全部实例之后，以及匹配的服务增加或减少时 | `names` 列出当前全部服务名。不在其中的服务已经没有实例，应从本地移除 |
| `configs` | 连接建立后一次 | `items` 列出全部匹配的键和修订号。重连后与本地对比，就能找出断线期间新建、修改和删除的配置 |
| `config` | 之后每次新建、修改、灰度或删除 | 与监听单个键相同，用 `key` 字段区分 |

- **权限。** 账号只会收到自己能读取的服务和配置，其他匹配的名称不会出现。在这个分组内没有任何读取权限时返回 403。授权改变后，新获准的名称会自动加入，被收回的名称按删除处理。
- **订阅目录。** 一条模式订阅占一行，`pattern` 为 true。按名称查找时，也会列出匹配该名称的模式订阅。
- **数量。** 一条连接接收全部匹配的内容。`*` 这类很宽的模式会收到整个分组的变化，只需要几个服务时请写得更具体。

## 查看每个客户端的配置版本

从 0.0.7 起，订阅目录会记录每个监听者收到的配置修订号。发布后可以用它确认哪些客户端已经收到通知。

```bash
auth="admin:$(cat src/Orbit/data/admin-password)"
curl -fsS -u "$auth" 'http://127.0.0.1:8848/api/v1/subscriptions?kind=config&group=DEFAULT_GROUP&name=checkout'
```

```json
{
  "total": 3, "page": 1, "pageSize": 50,
  "items": [{"clientId": "shop-web-1", "revision": 42, "state": "current"}],
  "versions": [
    {"revision": 42, "clients": 2, "state": "current"},
    {"revision": 41, "clients": 1, "state": "behind"}
  ],
  "latest": 42
}
```

上面只列出与版本有关的字段。

| `state` | 含义 |
| --- | --- |
| `current` | 与正式版相同 |
| `canary` | 正在灰度的版本 |
| `behind` | 既不是正式版，也不是正在灰度的版本。通常是还没有收到最新内容 |
| `null` | 没有记录修订号 |

- **汇总。** 同时指定 `kind=config`、`group` 和 `name` 时返回 `versions` 和 `latest`，统计包含其他页的连接。其他查询中两者为 `null`。
- **更新时间。** 修订号随连接的续约写入数据库，通知后约 5 秒内可以看到。刚发布时显示 `behind` 是正常的，持续很久才需要排查。
- **准确含义。** SSE 连接显示 Orbit 已经发出的修订号，长轮询显示客户端在请求中说明的修订号。应用是否已经使用新值，需要由应用自己的日志或指标确认。
- **没有记录的情况。** 服务订阅、按模式监听的客户端和 0.0.7 之前的节点上的连接显示 `null`。一次性读取配置的程序不在目录中。
- **控制台。** 在配置列表点“监听者”，可以看到各版本的客户端数量，每一行显示该客户端的版本。

## 压缩和重连

服务的完整列表可能有几百 KB。请求带上 `Accept-Encoding: gzip` 时，服务订阅返回 `Content-Encoding: gzip`，每个事件写出后立即可以解压。配置订阅只有修订号，不压缩。

自行实现客户端时按以下规则处理。

- 使用能边收边解压的方式，例如 zlib 的流式接口。有些库会等缓冲区写满才返回，事件会因此延迟。
- 连接没有终点，断开时也没有 gzip 的结尾校验。解压库报告内容不完整时按普通断线处理。
- 断线后随机等待一段时间再重连，并在连续失败时逐步延长。所有客户端同时重连会让节点刚启动就很繁忙。
- 连接时收到 429 表示这个节点的[长连接数量达到上限](operations.md#限制节点的流量)，改用其他节点。
- 收到 `retry` 字段表示节点准备停机，或它的连接比其他节点多。在给出的毫秒数内随机选一个时刻，改连其他节点。它随一次 `ping` 事件发送，约 1 秒后服务端断开连接。

各语言的 SDK 已经这样处理，无须设置。首次等待 0.1 到 2 秒，连续失败时上限依次为 4、8、10 秒。等待期间保留最后收到的实例。实测效果见[大服务的集中重连](performance.md#大服务的集中重连)。

## 接入 C# 应用

在[建立连接](client.md)的示例中，`appId` 填应用中心的编码，`clientId` 填参与灰度选择的稳定标识。两者均可省略。以下两个循环独立运行，实际应用应分别管理取消与异常，可在应用停止时取消共享令牌。

```csharp
await foreach (var state in orbit.Services.StreamAsync("orders", zones: ["east"], ct: ct))
{
    if (state.IsStale)
    {
        Console.WriteLine("连接中断，暂停分配新流量。");
        continue;
    }
    Console.WriteLine($"可用地址数 {state.Value.Count}");
}
```

```csharp
var key = new ConfigKey("checkout");

async Task ReloadAsync()
{
    try
    {
        var current = await orbit.Configs.ReadAsync(key, ct);
        Console.WriteLine($"修订号 {current.Value.Revision}，离线数据 {current.IsStale}");
    }
    catch (OrbitException ex) when (ex.Code == OrbitErrorCodes.ConfigNotFound)
    {
        Console.WriteLine("配置不存在，应用预设的缺省策略。");
    }
}

// 订阅连上之前不会有通知，所以先读取一次。启用离线快照后，服务端不可用时也能用旧版本启动。
await ReloadAsync();
await foreach (var change in orbit.Configs.StreamAsync(key, ct))
    await ReloadAsync();
```

- `Services.StreamAsync` 默认使用 `availableOnly=true`，仅推送启用、健康且权重大于零的实例。服务的[保护阈值](api.md#保护阈值)生效时也包含不健康的实例，此时事件中的 `protected` 为 true。断线时交付一次 `IsStale=true` 的空列表，恢复后重新交付当前路由表。若允许断网时使用旧数据，请显式调用已启用缓存的 `ReadAsync` 并检查时间。
- `Configs.StreamAsync` 交付修订通知，断线期间不会编造删除事件。重连后与最后一次修订号比较，灰度回退时修订号可能减小。通知不含正文，用 `ReadAsync` 读取才会更新[离线快照](client.md)，`GetAsync` 不会。配置内容的校验、切换、失败重试及降级由应用负责。
- SDK 用 `ResponseHeadersRead` 读取无限响应，连接建立阶段沿用 `HttpClient.Timeout`。读取帧等待超过 18 秒、收到 EOF、遇到暂时网络错误，或收到 408、429、499 和 5xx 时，会重新选择入口，并[随机等待后重连](#压缩和重连)。每次连接仍会校验指定的 `expectedClusterId`。授权拒绝、其他 4xx 或响应格式错误会终止枚举。
- `Services` 和 `Configs` 都提供 `StreamPatternAsync`，按模式订阅一批服务或配置，用法见[C# 客户端](client.md#按模式订阅)。
- 服务端只保留每条连接最新的待发视图。变更可能合并，不保证逐条送达，重连时也不会按历史编号补发。需要逐次变更记录时请使用审计与配置历史。

## 接口与权限

| 操作 | 查询参数与返回 |
| --- | --- |
| `GET /api/v1/services/stream` | 填写 `service` 或 [`pattern`](#按模式订阅一批服务或配置)，可传 `zones`、`availableOnly`、`incremental`，支持 [gzip](#压缩和重连)。HTTP 默认显示全部未过期实例。`service` 事件的结构与普通服务发现一致，另有 `service` 字段，`service-changes` 事件见[只接收变化的实例](#只接收变化的实例) |
| `GET /api/v1/configs/stream` | 填写 `key` 或 [`pattern`](#按模式订阅一批服务或配置)。事件名为 `config`，结构与批量监听中的一项一致。需要配置读取权限 |
| `POST /api/v1/configs/watch` | 批量监听请求体另可传 `appId`。同一请求内对重复键去重登记，`timeoutMs=0` 的立即比较不登记 |
| `GET /api/v1/subscriptions` | 管理员按 `namespaceId` 查看当前连接。可按 `kind=service` 或 `kind=config`、`group`、`name`、`appId` 精确筛选，`name` 还会找出匹配它的模式订阅。监听配置的连接附带[收到的修订号](#查看每个客户端的配置版本)。默认第 1 页，每页 50 行，最多 500 行 |

两个 SSE 地址均可传 `namespaceId`、`group`、`appId` 和 `clientId`，配置订阅另可传[灰度标签](releases.md#指定-ip-或标签) `labels`。应用编码和灰度标识由客户端声明，真实访问身份由认证结果中的用户名决定。目录按目标集群与空间隔离，`connectedAt` 和 `lastSeen` 使用数据库 Unix 毫秒时间。一次性读取以及旧版 `SubscribeAsync` 服务轮询不建立长期会话。

## 部署与诊断

- 反向代理需允许长响应并关闭缓存与缓冲。服务端每隔 4 到 5 秒用 `ping` 事件保活。设置空闲超时时须考虑数据库与网络抖动。不要将密码写入查询字符串。
- 每个节点对每个集群只运行一个变更读取循环，SSE 和配置长轮询共用。循环最多每 400 毫秒用一次查询检查各命名空间有无新提交，本机提交后立即检查。没有变更时，查库量不随资源数和连接数增长。
- 有新提交时，只重新读取该空间内被订阅的资源。实例失联和过期按租约时间检查。失联实例在恢复或过期之前，每轮都会重新读取。直接修改数据库不产生审计记录，最多约 40 秒后由定期核对发现。压测时应关注单个空间的写入频率和其中被订阅的资源数。
- 筛选条件相同的订阅者共用一份推送内容，只序列化一次。接收完整列表的连接会限速，间隔按列表大小乘以本节点订阅该服务的连接数计算，约为每秒 100 MiB，最长 5 秒，期间的变更合并为一次。小服务感觉不到限速，大服务请使用增量推送。
- 数据库中断不超过约 2 秒时，现有连接通常可以保留。更长的中断期间，节点[用内存继续推送](operations.md#数据库中断时继续工作)。节点不能使用内存时连接会关闭，由客户端重连到其他节点。
- 服务端推送数据前重新验证授权，同时等待推送的连接共用一次账号查询。空闲连接在每次心跳时成批核对账号版本。拒绝后发送 `denied` 并关闭连接，尚未开始响应时使用 HTTP 403。订阅目录使用独立的 `orbit_streams` 表，不进入灾备快照。正常退出主动清理，进程异常退出后 45 秒过期，后续接入或续约时回收。
- [多节点用例](../tests/streams.py)验证跨节点可见性、权限撤销、连接释放和批量长轮询。[真实 SDK 演练](../tests/sdk.py)验证入口停止后自动转移到存活节点。
