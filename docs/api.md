# Orbit JSON API

[首页](../README.md) · [OpenAPI 3.0](openapi.yaml) · [C# 客户端](client.md) · [升级说明](upgrade.md)

业务根地址为 `http://127.0.0.1:8848/api/v1`。以下表格省略此前缀。就绪检查独立位于 `GET /health`。请求和响应采用 UTF-8。GET 与 DELETE 从查询串定位资源，POST、PUT、PATCH 接受 `application/json` 对象。数字和布尔值按 JSON 原生类型传递。写入时请勿把读取结果整份回传，服务端会拒绝未声明的 JSON 字段。

## 请求范围

| 字段 | 缺省 | 含义 |
| --- | --- | --- |
| `namespaceId` | `public` | 业务环境。可以显式创建，也可由当前实例和配置推导 |
| `group` | `DEFAULT_GROUP` | 命名空间内的分组 |
| `zone` | `DEFAULT` | 业务实例所在的可用区 |
| `X-Orbit-Cluster` 请求头 | 入口节点所属集群 | 只有开启认证的管理员可以指定同库的其他服务端集群 |

业务标识去除两端空白后长度为 1 至 200，不接受控制字符。时间戳按 Unix 毫秒返回。认证启用时，API 客户端附带 `Authorization: Bearer <令牌>`。浏览器登录使用 HttpOnly Cookie，所有非 GET 业务请求还应带 `X-Orbit: console`。角色配置见[参数参考](settings.md)。

## 注册与发现

实例键由 `namespaceId, group, service, zone, ip, port` 组成。可写字段包括 `weight`（0 至 10000，默认 1）、`enabled`、`healthy`、`ephemeral`（均默认 true）和 `metadata`（字符串字典，规范化 JSON 最大 16 KiB）。响应另含 `lastBeat` 与 `stateTag`。

| 方法与资源 | 输入 | 成功结果 |
| --- | --- | --- |
| POST `/instances` | 实例键与设置 | 201 实例，键重复返回 409 |
| GET `/instances` | 实例键 | 200 实例，不存在或过期为 404 |
| PATCH `/instances` | 实例键、要修改的字段及可选 `expectedState` | 200 更新后的实例。传入 metadata 会整体替换 |
| DELETE `/instances` | 实例键及可选 `expectedState` | 204 无正文 |
| POST `/instances/heartbeat` | 实例键 | 200 返回 `intervalMs`，实例丢失返回 404 |
| GET `/services/instances` | `service`、命名空间、分组、可选 `zones` 和 `availableOnly` | 200 返回 `items` 数组，找不到时为空 |
| GET `/services` | 命名空间、分组、`page`、`pageSize` | 200 返回 `total` 及服务名数组 `items`。默认第 1 页，每页 20 条，最多 1000 条 |

### 注册、发现、清理

下列 Bash 示例使用默认本机环境。使用临时命名空间，执行完会清理实例。后面的配置示例沿用相同终端中的变量。

```bash
set -e
base=http://127.0.0.1:8848/api/v1
ns="api-$(date +%s)-$$"
body="{\"namespaceId\":\"$ns\",\"service\":\"orders\",\"zone\":\"east\",\"ip\":\"127.0.0.1\",\"port\":18081}"
target="namespaceId=$ns&service=orders&zone=east&ip=127.0.0.1&port=18081"
curl -fsS "$base/instances" -H 'Content-Type: application/json' -d "$body"
curl -fsS "$base/instances/heartbeat" -H 'Content-Type: application/json' -d "$body"
curl -fsS "$base/services/instances?namespaceId=$ns&service=orders&zones=east,west&availableOnly=true"
curl -fsS -X DELETE "$base/instances?$target"
```

- `availableOnly=true` 仅返回启用、健康且权重大于 0 的实例。缺省为 false，仍然排除已过期实例。调用方负责地址选择。
- 临时实例应按 `intervalMs` 周期续约。默认每 5 秒续约，距上次心跳满 15 秒变为不健康，满 30 秒移除。404 时先确认目标集群和实例键，再重新注册。持久实例通过 `ephemeral:false` 创建，由管理员维护健康状态。
- 管理端编辑或注销时，将读取到的 `stateTag` 作为 `expectedState` 提交。目标设置已变化会返回 409，重新读取后再决策。标记忽略心跳时间与临时健康波动。若删除后以完全相同设置重建，标记可能相同。

## 配置发布、监听与恢复

配置键由 `namespaceId, group, key` 组成。快照还包括 `format, content, revision, modifiedAt`。正文允许空字符串，不能含空字符，UTF-8 最多 256 KiB。格式支持 text、json、properties、yaml、xml、html，仅保存标记，不检查语法。

| 方法与资源 | 输入 | 成功结果 |
| --- | --- | --- |
| PUT `/configs` | 配置键、正文、格式及可选 `expectedRevision` | 200 该次提交的配置快照 |
| GET `/configs` | 配置键 | 200 当前快照，已删除或未创建为 404 |
| DELETE `/configs` | 配置键及可选 `expectedRevision` | 204 无正文 |
| GET `/configs/history` | 配置键 | 200 返回 `items`，按修订号倒序，跳过删除标记 |
| POST `/configs/watch` | `items` 中每项为配置键及上次读取的 `revision`，`timeoutMs` 为等待毫秒数 | 200 返回 `changes`。即使无变化也返回 JSON |

`expectedRevision=0` 要求当前配置不存在。正数要求与当前修订号完全一致。省略则无条件写入。相同正文和格式的重复发布返回原版本。只有格式改变也会生成新版本。版本号全库分配，同一个键的版本号可能不连续。

```bash
created=$(curl -fsS -X PUT "$base/configs" -H 'Content-Type: application/json' \
  -d "{\"namespaceId\":\"$ns\",\"key\":\"color\",\"content\":\"blue\",\"expectedRevision\":0}")
rev=$(printf '%s' "$created" | python3 -c 'import json,sys; print(json.load(sys.stdin)["revision"])')
curl -fsS "$base/configs/watch" -H 'Content-Type: application/json' \
  -d "{\"items\":[{\"namespaceId\":\"$ns\",\"key\":\"color\",\"revision\":0}],\"timeoutMs\":0}"
curl -fsS -X DELETE "$base/configs?namespaceId=$ns&key=color&expectedRevision=$rev"
curl -fsS "$base/configs/history?namespaceId=$ns&key=color"
```

每次可监听 1 至 256 项。等待范围 0 至 30000 毫秒，默认 30000，0 表示立即比较。每个变化项包含配置键、当前 `revision` 和 `deleted`。未持有配置时传 0。服务端当前不存在而客户端仍持有旧值时返回 `revision: 0, deleted: true`。无变化时返回 `{"changes":[]}`。取回最新快照并应用成功后，再携带该快照版本继续监听。长轮询只通知当前差异，不能用于逐条重放所有中间变更。

每个键保留最近 30 次变更，删除标记也占名额。恢复已删除的配置可按原键查询历史，选取保留的 `content` 与 `format`，再用 `expectedRevision: 0` 发布。恢复仍存在的配置应传当前版本。两种情况都要先核对返回状态。

## 管理与会话

| 方法与资源 | 权限及返回 |
| --- | --- |
| POST `/session` | 提交 `username` 和 `password`，成功返回角色并设置 Cookie。仅启用认证后可用 |
| DELETE `/session` | 注销当前浏览器，返回 204 |
| GET `/overview?namespaceId=public` | 当前空间的实例、配置正文和最近 100 条审计，另含目标集群的节点和命名空间 |
| GET `/clusters` | 数组，每项含 `clusterId`、`onlineNodes` 和 `totalNodes`。认证管理员可见全部同库集群 |
| PUT `/namespaces` | 管理员传 `namespaceId` 和可选 `description`，创建或更新描述，返回 204 |
| DELETE `/namespaces` | 管理员按 `namespaceId` 删除空空间，保留历史和审计，返回 204 |

reader 可读和监听，writer 还可写实例与配置，admin 可额外管理空间并跨集群操作。业务失败的响应是 Problem Details JSON，程序应判断 HTTP 状态码，`detail` 供人阅读。400 为参数错误，401 需认证，403 无权限或请求来源不符，404 未找到，409 并发冲突或资源非空，413 内容过大，415 请求格式错误，429 登录限流，503 存储异常或节点未就绪。写请求超时后先查实际状态，再决定是否重试。
