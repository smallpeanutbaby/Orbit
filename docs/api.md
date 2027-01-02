# Orbit HTTP API

**简体中文** · [English](api.en.md)

[首页](../README.md) · [OpenAPI 3.0](openapi.yaml) · [账号与授权](identity.md) · [配置发布](releases.md) · [C# 客户端](client.md) · [升级说明](upgrade.md)

每次请求先选服务端集群，再用命名空间和分组定位业务资源。服务通过 `service` 识别，配置通过 `key` 识别。下文业务路径都省略 `/api/v1`，只有 `/health`、`/health/live`、`/health/read` 和 `/metrics` 直接挂在站点根路径。

| 要做的事 | 从这里开始 |
| --- | --- |
| 建立应用、关联资源及查询拓扑 | [应用 API 与 SDK](applications.md) |
| 查询谁在订阅、用 SSE 接收服务和配置变化 | [实时订阅](streams.md) |
| 克隆配置、核对及调整空间容量 | [克隆与配额](capacity.md) |
| 检查数据库写入权、Raft 任期和投票成员 | [写入共识](consensus.md) |
| 连接实例、上报存活、接收地址变化 | [注册与发现](#注册与发现) |
| 保存、读取或恢复一个配置 | [配置与修订](#配置与修订) |
| 在两个空间之间复制一批配置 | [列表与批量迁移](#列表与批量迁移) |
| 先审核，逐步推送给客户端 | [审批与灰度](#审批与灰度) |
| 给团队分配权限或撤销访问 | [会话与账号](#会话与账号) |
| 检查就绪状态、清理旧节点或翻阅操作记录 | [运行与管理](#运行与管理) |

## 请求约定

- GET 与 DELETE 使用查询串。包含请求体时发送 UTF-8 的 `application/json` 对象。数字和布尔值要用 JSON 原生类型。服务端会拒绝未知字段和重复字段，提交修改时只传命令允许的字段。
- 单次请求体最大 1 MiB。时间戳为 Unix 毫秒。业务标识去掉首尾空白后长度为 1 到 200，禁止控制字符。含空格、加号等特殊字符的查询值应分别编码，可使用 `curl -G --data-urlencode`。
- 程序用 HTTP Basic 认证提供账号和密码，curl 写作 `-u "用户名:密码"`。也可以只用密码，写作 `Authorization: Bearer <密码>`。显式提供认证头时，即使无效也不会回退到浏览器会话。浏览器使用 HttpOnly Cookie，发出受保护的非 GET 请求还须带 `X-Orbit: console`。
- 下表中的服务端集群与可用区彼此独立。切换集群不会改变实际处理请求的入口节点。

| 字段 | 缺省值 | 用途 |
| --- | --- | --- |
| 请求头 `X-Orbit-Cluster` | 入口节点所属集群 | 已认证的管理员可指定同库其他集群 |
| 请求头 `Cache-Control` | 始终返回当前内容 | 读取配置和查询服务时写 `max-age=1`，表示可以接受 1 秒内的内容，由[节点内存](architecture.md#节点内存中的读取)直接响应。频繁读取时使用，写入后要立即看到结果，或者刚收到变更通知时不要带。实例的 `lastBeat` 可能是 10 秒内的，健康状态不受影响 |
| `namespaceId` | `public` | 空间可显式创建，也可由业务数据产生。受限账号读取概览时默认首个授权空间 |
| `group` | `DEFAULT_GROUP` | 配置列表和导出省略时查询全部授权分组 |
| `zone` | `DEFAULT` | 实例所在的可用区，名称不能包含逗号 |

下面的本机 Bash 示例可连续执行，需 curl、Python 3 和一个按默认参数启动的本机节点。请在仓库根目录执行，示例从 `src/Orbit/data/admin-password` 读取自动生成的管理员密码。使用随机空间，避免覆盖已有业务键。

```bash
set -e
base=http://127.0.0.1:8848/api/v1
auth="admin:$(cat src/Orbit/data/admin-password)"
ns="api-$(date +%s)-$$"
json='Content-Type: application/json'
curl -fsS -u "$auth" "$base/identity"
```

## 注册与发现

实例键由 `namespaceId`、`group`、`service`、`zone`、`ip`、`port` 组成。IPv4 或 IPv6 地址与端口分别传入。服务名不能包含 `@@`。以下示例依次执行注册、续约、按可用区发现、条件注销。注册响应中的 `stateTag` 描述实例设置，管理端可以用它检测过期编辑。

```bash
body="{\"namespaceId\":\"$ns\",\"service\":\"orders\",\"zone\":\"east\",\"ip\":\"127.0.0.1\",\"port\":18081}"
target="namespaceId=$ns&service=orders&zone=east&ip=127.0.0.1&port=18081"
created=$(curl -fsS -u "$auth" "$base/instances" -H "$json" -d "$body")
tag=$(printf '%s' "$created" | python3 -c 'import json,sys; print(json.load(sys.stdin)["stateTag"])')
curl -fsS -u "$auth" "$base/instances/heartbeat" -H "$json" -d "$body"
curl -fsS -u "$auth" "$base/services/instances?namespaceId=$ns&service=orders&zones=east,west&availableOnly=true"
curl -fsS -u "$auth" -X DELETE "$base/instances?$target&expectedState=$tag"
```

| 方法与资源 | 输入 | 成功结果 |
| --- | --- | --- |
| POST `/instances` | 实例键与设置 | 201，返回完整实例。键重复返回 409 |
| GET `/instances` | 实例键 | 200，返回实例。已过期或不存在返回 404 |
| PATCH `/instances` | 实例键、待修改字段和可选 `expectedState` | 200，返回新设置。提交 `metadata` 将替换业务元数据 |
| DELETE `/instances` | 实例键及可选 `expectedState` | 204，无正文 |
| POST `/instances/batch` | `action` 为 `register`、`update` 或 `remove`，`items` 为 1 到 100 项实例键与设置 | 200，返回 `count` 和处理后的 `items`。任何一项失败时整批不生效 |
| POST `/instances/heartbeat` | 实例键及可选 `expectedState` | 200，返回 `intervalMs`。过期返回 404，设置不匹配返回 409 |
| GET `/services/instances` | 服务名、空间、分组，可选 `zones`、`availableOnly` | 200，返回 `items` 数组和保护是否生效 `protected`，无匹配项时数组为空 |
| GET `/services` | 空间、分组、`page`、`pageSize` | 200，返回可见服务总数 `total` 和服务名数组 `items`。默认第 1 页，每页 20，最多 1000 |
| GET、PUT、DELETE `/services/settings` | 空间、分组、`service`，保存时另传 `protectThreshold` 和 `description` | 读取、保存服务设置，或恢复默认值。DELETE 返回 204 |

**可用性。** `weight` 取 0 到 10000，默认 1。`enabled`、`healthy`、`ephemeral` 默认 true。`metadata` 是字符串字典，规范化 JSON 最大 16 KiB。`availableOnly=true` 筛选启用、健康且权重大于零的实例。默认排除过期实例，保留未过期但不健康的实例。可用区列表用逗号分隔。

**续约。** 临时实例按响应的 `intervalMs` 安排下次续约。默认每 5 秒续约，失联满 15 秒变为不健康，满 30 秒过期。404 时先核对入口集群和实例键，再决定是否重新注册。持久实例设置 `ephemeral:false`，可由管理员配置[主动探活](settings.md)。心跳时间和临时健康变化不会改变 `stateTag`。手动注册删除后以完全相同的设置重建可能得到相同标记。

**断线移除。** GET `/instances/connection` 保持一条代表临时实例的 SSE 连接，查询参数是实例键和 `registration`，后者为注册响应中 `metadata` 的 `orbit.registration`。建立连接时续约一次，之后服务端每 5 秒发送 `ping`，客户端仍要照常发送心跳。连接意外断开 2 秒后，没有新的心跳和新的连接就移除实例，[规则和限制](discovery.md#进程崩溃后立即移除)见服务发现。实例不存在返回 404，代次不符返回 409。

**托管实例**使用 `metadata` 内的保留键 `orbit.registration`。临时注册请求带此键时服务端分配新的注册标识，客户端不能指定最终值。业务字段与保留键合计仍受 16 KiB 限制。PATCH 省略、清空或整体替换业务元数据时，保留同一临时实例的标识。修改该标识会返回 409，转为持久实例会移除标识。建议业务调用方直接使用 [MaintainAsync](client.md)，不要在自定义元数据中加入此键。

### 批量管理实例

一次提交可以处理同一空间的 1 到 100 个实例，要么全部生效，要么全部不生效。错误消息以“第 N 项”开头，指出哪一项有问题。同一批中不能重复出现同一个实例。

```bash
curl -fsS -u "$auth" "$base/instances/batch" -H "$json" -d "{\"action\":\"register\",\"items\":[
  {\"namespaceId\":\"$ns\",\"service\":\"orders\",\"ip\":\"10.0.0.1\",\"port\":8080,\"ephemeral\":false},
  {\"namespaceId\":\"$ns\",\"service\":\"orders\",\"ip\":\"10.0.0.2\",\"port\":8080,\"ephemeral\":false}]}"
curl -fsS -u "$auth" "$base/instances/batch" -H "$json" -d "{\"action\":\"update\",\"items\":[
  {\"namespaceId\":\"$ns\",\"service\":\"orders\",\"ip\":\"10.0.0.1\",\"port\":8080,\"weight\":5},
  {\"namespaceId\":\"$ns\",\"service\":\"orders\",\"ip\":\"10.0.0.2\",\"port\":8080,\"healthy\":false}]}"
```

`update` 只修改每一项中明确给出的字段。`remove` 会跳过已经不存在的实例，`count` 是实际移除的数量。各项都可以带 `expectedState`，防止覆盖别人刚做的修改。

### 运维设置

应用每次启动都会重新注册，并提交自己的权重、启用状态和元数据。要让管理员的修改在应用重启后仍然有效，用 `override` 保存为运维设置，它优先于应用提交的值，直到用 `restore` 撤销。

```bash
curl -fsS -u "$auth" "$base/instances/batch" -H "$json" -d "{\"action\":\"override\",\"items\":[
  {\"namespaceId\":\"$ns\",\"service\":\"orders\",\"ip\":\"10.0.0.1\",\"port\":8080,\"weight\":0}]}"
curl -fsS -u "$auth" "$base/instances/overrides?namespaceId=$ns&service=orders"
curl -fsS -u "$auth" "$base/instances/batch" -H "$json" -d "{\"action\":\"restore\",\"items\":[
  {\"namespaceId\":\"$ns\",\"service\":\"orders\",\"ip\":\"10.0.0.1\",\"port\":8080}]}"
```

- 只能设置 `weight`、`enabled` 和 `metadata`。再次保存时，没有填写的字段保留之前的设置。元数据与应用的合并，同名的键以运维设置为准，最大 4 KiB。
- 保存和撤销都立即生效并通知订阅者，不影响续约。应用自己调用 PATCH 时，只更新撤销后要恢复的值。
- 设置按空间、分组、服务、可用区、IP 和端口保存，实例注销或过期后仍然保留，也可以在实例注册之前保存。IP 会重新分配给其他应用的环境（例如 Kubernetes）不适合长期保留，用完请撤销。
- 列表中的 `own` 是应用自己提交的值，实例从未注册过时为 `null`。省略 `service` 时列出整个空间。
- 保存和撤销需要服务的写权限，审计分别记录 `instance.override` 和 `instance.restore`。
- 集群滚动升级期间，旧版本节点不认识运维设置，请在全部节点升级到 0.0.7 后再使用。

### 保护阈值

大量实例同时变得不健康，往往是网络或注册中心一侧的问题，应用本身仍能工作。这时如果只返回剩下的少数健康实例，全部流量会把它们压垮。为服务设置保护阈值后，健康实例的占比一旦低于阈值，`availableOnly=true` 的查询和订阅会同时返回不健康的实例，并给出 `protected: true`。

```bash
curl -fsS -u "$auth" -X PUT "$base/services/settings" -H "$json" \
  -d "{\"namespaceId\":\"$ns\",\"service\":\"orders\",\"protectThreshold\":0.6,\"description\":\"订单服务\"}"
curl -fsS -u "$auth" "$base/services/instances?namespaceId=$ns&service=orders&availableOnly=true"
curl -fsS -u "$auth" -X DELETE "$base/services/settings?namespaceId=$ns&service=orders"
curl -fsS -u "$auth" "$base/instances/batch" -H "$json" -d "{\"action\":\"remove\",\"items\":[
  {\"namespaceId\":\"$ns\",\"service\":\"orders\",\"ip\":\"10.0.0.1\",\"port\":8080},
  {\"namespaceId\":\"$ns\",\"service\":\"orders\",\"ip\":\"10.0.0.2\",\"port\":8080}]}"
```

- `protectThreshold` 取 0 到 1，默认 0，表示不保护。上例中两个实例只有一个健康，占比 50% 低于 60%，所以两个都会返回。
- 占比在请求选定的可用区内计算，分母是已启用且权重大于零的实例。
- 停用、权重为零和已经过期的实例始终不会返回。临时实例失联超过过期时间后仍会移除，保护只在此之前有效。
- 没有实例的服务也可以先保存设置，它会出现在服务列表中。

## 配置与修订

配置键由 `namespaceId`、`group`、`key` 组成。快照包含键、`format`、`content`、`revision` 和 `modifiedAt`。正文按 UTF-8 计算，最多 256 KiB，不能含空字符。文本可以为空字符串。发布时检查 JSON、YAML、XML 和 properties 的格式，text 和 html 按普通字符串保存。JSON 禁止重复属性，XML 禁止 DTD，JSON、YAML 和 XML 最多嵌套 64 层，properties 检查 Unicode 转义。

| 方法与资源 | 输入 | 结果 |
| --- | --- | --- |
| PUT `/configs` | 配置键、`content`、可选 `format`、`expectedRevision` | 200，返回本次提交的快照 |
| GET `/configs` | 配置键、可选 `clientId` 和 `labels` | 200，返回生效快照。已删除或未创建返回 404 |
| DELETE `/configs` | 配置键和可选 `expectedRevision` | 204，无正文 |
| GET `/configs/history` | 配置键 | 200，`items` 按修订号倒序，跳过删除记录 |
| POST `/configs/restore` | 配置键、来源 `revision`、当前 `expectedRevision` | 200，复制历史正文和格式，返回生效快照 |
| POST `/configs/watch` | `items` 中每项为配置键和上次读取的 `revision`，可选 `timeoutMs`、`clientId`、`labels` | 200，返回 `changes` 数组 |

`expectedRevision=0` 表示当前键必须不存在，正整数要求与当前稳定版完全一致。直接发布和删除省略时不检查版本。相同正文和格式的重复发布沿用原版本，只改格式也会产生新版本。稳定版修订号在全库分配，同一键的编号可能不连续。每个键保留最近 30 次变更，删除记录也占一个名额。

下面用 0 作为监听起点检查新建的键。删除时提交刚得到的版本号，找回时将历史版本号作为来源，另传 0 防止覆盖已经重建的配置。

```bash
created=$(curl -fsS -u "$auth" -X PUT "$base/configs" -H "$json" \
  -d "{\"namespaceId\":\"$ns\",\"key\":\"color\",\"content\":\"blue\",\"expectedRevision\":0}")
rev=$(printf '%s' "$created" | python3 -c 'import json,sys; print(json.load(sys.stdin)["revision"])')
curl -fsS -u "$auth" "$base/configs/watch" -H "$json" \
  -d "{\"items\":[{\"namespaceId\":\"$ns\",\"key\":\"color\",\"revision\":0}],\"timeoutMs\":0}"
curl -fsS -u "$auth" -X DELETE "$base/configs?namespaceId=$ns&key=color&expectedRevision=$rev"
curl -fsS -u "$auth" "$base/configs/list?namespaceId=$ns&deleted=true"
curl -fsS -u "$auth" "$base/configs/restore" -H "$json" \
  -d "{\"namespaceId\":\"$ns\",\"key\":\"color\",\"revision\":$rev,\"expectedRevision\":0}"
```

每次可监听 1 至 256 项，等待范围 0 到 30000 毫秒，默认 30000。没有变化时响应为 `{"changes":[]}`。删除后对应项为 `revision: 0, deleted: true`。读取新快照并应用成功后再更新本地修订号。长轮询只报告当前差异，无法重放期间的每一次变更。

`labels` 用于[按标签灰度](releases.md#指定-ip-或标签)。查询串中写成 `labels=region=hz,env=test`，监听请求体中是 `{"region":"hz","env":"test"}` 这样的对象。最多 16 个标签，名和值各 1 到 64 个字符，不能含逗号和等号。

响应头 `X-Orbit-Captured-At` 只在数据库不可用时出现，表示内容来自节点内存中的副本，值为副本最后一次与数据库核对的时间。见[数据库中断时继续工作](operations.md#数据库中断时继续工作)。

## 列表与批量迁移

| 方法与资源 | 参数 | 结果 |
| --- | --- | --- |
| GET `/configs/list` | `namespaceId`、精确 `group`、键名子串 `key`、正文文字 `content`、`page`、`pageSize`、`deleted` | 默认每页 50 条，返回 `total` 和元数据 `items`。`deleted=true` 只列仍处于删除状态的键 |
| GET `/configs/export` | 同列表，但不支持查询删除记录 | 默认每页 100 条，返回 `namespaceId` 和带正文的 `items`。响应头 `X-Orbit-Total`、`X-Orbit-Page` 标明可读总量和当前页 |
| POST `/configs/import` | 同一空间的 `namespaceId` 及 1 到 100 项 `items` | 返回 `imported`。键重复、无权写入或任一项校验失败时整批回滚 |
| POST `/configs/delete` | 同一空间的 `namespaceId` 及 1 到 100 项 `items`，每项有 `key` 和当前的 `expectedRevision` | 返回 `deleted`。任何一项已变化、正在灰度或无权修改时全部保留 |
| PUT `/configs/description` | `namespaceId`、`group`、`key`、`description` | 返回保存后的说明。传空字符串可移除 |

列表和导出都从第 1 页开始，每页最多 100 条。只有元数据权限的键不会导出。导出使用稳定版，各项的 `expectedRevision` 为 0。导入时若省略该字段，同样只允许新建。覆盖已有键须显式提交目标库中该键当前的修订号。多页期间如有并发写入，应核对源和目标清单。大正文可能使单页导出超过 1 MiB，请拆分后导入。下面把刚恢复的配置复制到新的空间，正文只通过管道传递。

```bash
set -o pipefail
curl -fsS -u "$auth" "$base/configs/export?namespaceId=$ns&pageSize=10" |
  python3 -c 'import json,sys; d=json.load(sys.stdin); d["namespaceId"]+="-copy"; print(json.dumps(d))' |
  curl -fsS -u "$auth" "$base/configs/import" -H "$json" --data-binary @-
curl -fsS -u "$auth" "$base/configs?namespaceId=$ns-copy&key=color"
```

### 按正文查找

用 `content` 查找正文中包含某段文字的配置。每项的 `match` 给出第一处匹配的行号和这一行的内容，长行只保留附近的 160 个字符。

```bash
curl -fsS -u "$auth" -G "$base/configs/list" --data-urlencode "namespaceId=$ns" --data-urlencode "content=blue"
```

- 区分大小写，最多 200 个字符，不能换行。可以和 `group`、`key` 一起使用，不能和 `deleted` 一起使用。
- 只在有读取权限的配置中查找。只能查看元数据的配置不会出现，也不计入总数。
- 启用[正文加密](releases.md#存储密钥和轮换)后，服务端需要逐条解密再比较，一次最多检查 5000 条，超过时先指定分组或配置键。
- 查找的文字会出现在请求地址中，代理可能把它写进访问日志，所以不要用它查找密码。

### 配置说明

说明用来记录配置的用途和负责人，最多 400 个字符。它不属于正文：修改说明不会产生新版本，也不会通知正在监听的应用。强制审批只约束正文，说明可以直接修改，修改会写入审计。

`PUT /configs` 和导入也可以带上 `description`，省略时保留原来的说明。导出、克隆和备份会带走说明，删除后再找回时说明还在。

启用正文加密后，说明仍以明文保存，只能查看元数据的账号也能看到。不要在说明里写密码。

## 审批与灰度

`GET /identity` 返回入口集群的 `requireApproval`。启用强制审批后，直接发布、删除、导入、恢复均返回 409。先由具有目标键写权限的账号提交申请，再由另一个审批人处理。审批人是 `admin`，或对该键有 [`approve` 权限](identity.md#设置审批人)的账号。任何人都不能审批自己提交的申请。

| 方法与资源 | 输入与约束 |
| --- | --- |
| POST `/configs/releases` | 发布内容与必填的 `expectedRevision`。删除时传 `delete:true` 并省略 `content`。默认 `percentage=100`，只有更新已有键时可指定 1 到 99。`targets` 指定[优先命中的 IP 和标签](releases.md#指定-ip-或标签)，此时 `percentage` 可以是 0 到 99，默认 0。灰度申请可以用 `priority` 设置[判断顺序](releases.md#同时灰度多个版本)，范围 1 到 100，默认 50 |
| GET `/configs/releases` | 指定 `namespaceId`，按编号倒序返回可读申请摘要 `items`。最多 50 条，下一页传 `before=<上一页最后的 id>` |
| GET `/configs/releases/{id}` | 指定 `namespaceId`，返回申请详情和候选正文 |
| POST `/configs/releases/{id}/approve` | 审批人批准待审申请。全量申请直接生效，灰度申请进入 `canary` |
| POST `/configs/releases/{id}/reject` | 审批人驳回待审申请 |
| POST `/configs/releases/{id}/promote` | 审批人将灰度版本转为稳定版，同一配置的其他灰度随之结束 |
| POST `/configs/releases/{id}/cancel` | 原作者或原审核者可撤销待审或灰度申请，须仍有写权限或审批权限。灰度期间稳定版保持原值 |

四个状态变更操作通过查询串传 `namespaceId`，无需正文。审核和放量都会重新校验稳定版，基线过期应重新核对变更后提交申请。一个键最多可以[同时灰度 10 个版本](releases.md#同时灰度多个版本)。查询和监听使用相同的 `clientId` 和 `labels` 才能命中相同的灰度结果。两者都省略时使用稳定版。灰度修订号仅用于相等比较，撤销或全量发布后数值可能变小。

以下示例需要两个账号。将 `ORBIT_WRITER` 设为可写入 `public` 下默认分组的非管理员密码，`ORBIT_ADMIN` 设为管理员密码。先审批新建，再审批 10% 灰度并撤销，最后审批删除演示键。

```bash
set -e
base=http://127.0.0.1:8848/api/v1
key="sample-$(date +%s)-$$"
writer="Authorization: Bearer ${ORBIT_WRITER:?请设置写入账号的密码}"
admin="Authorization: Bearer ${ORBIT_ADMIN:?请设置管理员密码}"
submit_release() {
  curl -fsS "$base/configs/releases" -H "$writer" -H 'Content-Type: application/json' \
    -d "{\"key\":\"$key\",$1}" |
    python3 -c 'import json,sys; print(json.load(sys.stdin)["id"])'
}
first=$(submit_release '"expectedRevision":0,"content":"blue"')
curl -fsS -X POST "$base/configs/releases/$first/approve" -H "$admin"
rev=$(curl -fsS "$base/configs?key=$key" -H "$writer" |
  python3 -c 'import json,sys; print(json.load(sys.stdin)["revision"])')
trial=$(submit_release "\"expectedRevision\":$rev,\"content\":\"green\",\"percentage\":10")
curl -fsS -X POST "$base/configs/releases/$trial/approve" -H "$admin"
curl -fsS "$base/configs?key=$key&clientId=worker-7" -H "$writer"
curl -fsS -X POST "$base/configs/releases/$trial/cancel" -H "$writer"
cleanup=$(submit_release "\"expectedRevision\":$rev,\"delete\":true")
curl -fsS -X POST "$base/configs/releases/$cleanup/approve" -H "$admin"
```

## 会话与账号

| 方法与资源 | 说明 |
| --- | --- |
| POST `/session` | 个人或部署账号提交 `username` 和 `password`。返回用户名与角色，设置四小时 Cookie。每来源 IP 每分钟最多 12 次 |
| DELETE `/session` | 清除当前浏览器 Cookie，返回 204 |
| GET、POST `/accounts` | 已认证管理员查询账号或创建个人、服务身份，创建时返回 201 和新密码 |
| PUT `/accounts/{username}` | 按账号 `version` 整体替换授权和启用状态 |
| POST `/accounts/{username}/rotate` | 以 `version` 更换密码并撤销旧会话 |
| POST `/accounts/{username}/revoke` | 以 `version` 撤销密码和全部会话 |

账号授权按空间、分组、资源类型和名称组合。服务账号只能调用接口，不能登录控制台。完整请求示例和禁用后重新启用的步骤见[账号与授权](identity.md)。

## 运行与管理

| 方法与资源 | 可见范围与结果 |
| --- | --- |
| GET `/health`（站点根路径） | 公开就绪检查，同时检查节点续约、数据库会话归属和租约有效期。成功为 200，未就绪为 503 |
| GET `/health/live`（站点根路径） | 公开存活检查，不访问数据库。进程能响应即为 200 |
| GET `/health/read`（站点根路径） | 公开读取检查，就绪或能用内存副本响应配置读取时为 200，否则为 503。`status` 分别为 `UP` 和 `DEGRADED` |
| GET `/metrics`（站点根路径） | 管理员读取入口进程的 Prometheus 文本指标 |
| GET `/identity` | 入口的 `clusterId`、`nodeId`、`version`、`requireApproval`，不随请求头选择改变 |
| GET `/overview` | 按 `namespaceId` 返回授权内实例与配置元数据、空间列表、身份和授权。只有管理员有节点及最近 100 条审计。配置正文须按键读取 |
| GET `/clusters` | 返回含 `clusterId`、`onlineNodes`、`totalNodes` 的数组。认证管理员能列出同库有节点记录的集群 |
| PUT、DELETE `/namespaces` | 管理员创建或更新描述，也可按 `namespaceId` 删除空空间，成功为 204。删除会永久清除该空间的配额、配置历史和已结束的发布申请，保留审计。默认空间不能删除 |
| GET `/audit` | 管理员按空间倒序查询审计。默认每页 50 条，`pageSize` 最大 200。下一页将上次的 `nextBefore` 传入 `before`，为 null 时结束 |
| GET `/alerts` | 管理员读取本节点 `nodeId`、续约状态 `ready` 和当前告警 `items` |
| DELETE `/nodes` | 管理员通过 `nodeId` 退役已离线节点。成功返回 204，仍在线时返回 409 |
| POST `/nodes/drain`、`/nodes/balance` | 管理员[迁出一个节点的长连接，或平衡各节点的连接数](operations.md#迁移长连接) |
| GET、PUT、DELETE `/runtime-settings` | 管理员[不重启修改日志级别、流量上限和部分开关](operations.md#不重启修改设置)。PUT 整体替换，DELETE 恢复启动设置，用 `nodeId` 指定单个节点 |

## 错误处理

响应头 `X-Trace-Id` 可用于关联请求与服务日志。错误响应使用 `application/problem+json`，程序按其中的 `code` 判断具体原因，取值见[错误码](errors.md)。遇到不认识的错误码时按 HTTP 状态码处理。`detail` 提供给操作人阅读。成功的 204 响应不包含 JSON。若写请求超时，先核对服务端状态，避免重复提交。

| 状态 | 下一步 |
| --- | --- |
| 400、413、415 | 检查参数与语法、字节上限、Content-Type |
| 401、403 | 401 核对账号和密码。403 核对资源授权、目标集群、请求来源及控制台标识。经 HTTPS 代理访问时还须[登记代理](operations.md#通过-https-反向代理访问) |
| 404、405 | 检查资源是否存在、临时实例是否过期、方法是否正确 |
| 409 | 重新读取当前修订、实例设置、账号版本或申请状态，检查审批策略和空间非空约束 |
| 429、503 | 登录限流时等候下一窗口，节点未就绪或存储异常时检查健康和告警 |
