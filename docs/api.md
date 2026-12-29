# Orbit HTTP API

接口以 [Nacos v1 HTTP](https://nacos.io/en/docs/v1/open-api/) 为参考。以下示例适用于未开启认证的本机模式。开启认证后需在每条命令中使用 `-H "Authorization: Bearer $ORBIT_TOKEN"`。

下列示例使用 Bash 和 curl。请求参数通过查询字符串或 URL 编码表单传递，使用 UTF-8。接口默认使用 `public` 命名空间、`DEFAULT_GROUP` 分组和 `DEFAULT` 集群。示例会在 `orbit-example` 命名空间中写入数据。

```sh
base=http://127.0.0.1:8848/nacos/v1

# 注册一个持久实例。直接使用 HTTP 注册时必须显式指定 ephemeral=false 才会持久化
curl -fsS "$base/ns/instance" \
  -d 'namespaceId=orbit-example&serviceName=orders&ip=127.0.0.1&port=8080&ephemeral=false'

# 发现可用实例
curl -fsS "$base/ns/instance/list?namespaceId=orbit-example&serviceName=orders&healthyOnly=true"

# 发布并读取配置。expectedRevision=0 仅允许新建
curl -fsS "$base/cs/configs" \
  -d 'tenant=orbit-example&group=DEFAULT_GROUP&dataId=orders.yaml&type=yaml&expectedRevision=0' \
  --data-urlencode 'content=pageSize: 20'
curl -i "$base/cs/configs?tenant=orbit-example&group=DEFAULT_GROUP&dataId=orders.yaml"
```

## 接口与行为

| 方法 | 路径 | 用途 |
| --- | --- | --- |
| GET | `/health` | 节点就绪检查，租约续约过期后返回 503 |
| POST | `/api/login` | 表单字段 username 和 password。成功返回用户角色并设置 HttpOnly Cookie |
| POST | `/api/logout` | 清除浏览器的会话 Cookie |
| GET | `/api/clusters` | 按权限列出集群与在线节点数 |
| POST / DELETE | `/api/namespaces` | 管理员创建或编辑、删除空命名空间，参数 namespaceId、description |
| POST / PUT | `/nacos/v1/ns/instance` | 注册或覆盖 / 部分更新已有实例 |
| GET / DELETE | `/nacos/v1/ns/instance` | 查询单个实例 / 注销 |
| GET | `/nacos/v1/ns/instance/list` | 发现实例，可指定 `clusters` 与 `healthyOnly` |
| GET | `/nacos/v1/ns/service/list` | 以 `pageNo`、`pageSize` 分页，返回 `count` 和 `doms` |
| PUT | `/nacos/v1/ns/instance/beat` | 接受 ip、port 等表单字段或 `beat` JSON 字符串 |
| POST / GET / DELETE | `/nacos/v1/cs/configs` | 发布 / 读取原文 / 删除配置 |
| POST | `/nacos/v1/cs/configs/listener` | 最长 30 秒的配置长轮询 |
| GET | `/api/overview?namespaceId=public` | 控制台的命名空间、实例和当前配置快照 |
| GET | `/api/history?namespaceId=public&group=DEFAULT_GROUP&dataId=orders.yaml` | 按时间倒序返回可恢复的内容版本 |

### 实例

实例由 `namespaceId + groupName + serviceName + clusterName + ip + port` 定位。可传入 `weight`、`enabled`、`healthy`、`ephemeral` 及扁平 JSON 对象字符串 `metadata`。默认权重 1。指定 `createOnly=true` 时注册已存在的实例会返回 409。查询可用实例时，`healthyOnly=true` 同时排除未启用、零权重和不健康的实例。客户端自行按权重选择节点。

- HTTP 注册默认是临时实例，默认每 5 秒发一次心跳。15 秒未收到心跳会标为不健康，30 秒后移除。心跳响应体含 `clientBeatInterval` 和 `code`，10200 表示成功，20404 表示实例不存在，需重新注册。
- 控制台默认注册持久实例。持久实例不依赖心跳，健康状态由管理者设置，Orbit 不会主动访问业务地址。重启时仅恢复持久实例。
- 服务列表由实例推导。移除最后一个实例后，服务从列表消失。命名空间列表包含显式创建的命名空间及当前数据中出现的命名空间。删除空命名空间不会清除历史和审计记录。

### 配置

配置由 `tenant + group + dataId` 定位，`tenant` 与控制台的命名空间 ID 对应。内容用 `content` 传递，最大 256 KiB。类型支持 text、json、properties、yaml、xml、html，仅作为标记，不解析或执行内容。GET 响应头包含 `Content-MD5` 和 `X-Config-Revision`。不存在时返回 404。

- 发布或删除时可传 `expectedRevision`。0 要求当前配置不存在，正数要求当前版本一致，冲突返回 409。省略时无条件写入。控制台默认执行版本检查。重复发布相同内容和类型不会生成新版本。
- 版本号由数据库全局递增。每个配置键保留最近 30 次变更，含删除标记。删除后当前内容不可读，但旧内容可能仍在历史中。可通过历史接口找回旧版本再发布。
- 长轮询使用表单字段 `Listening-Configs`。每条记录按 dataId、group、内容 MD5、可选 tenant 的顺序排列。字段分隔为字符 0x02，记录以 0x01 结束。首次监听的 MD5 可为空。请求头 `Long-Pulling-Timeout` 单位为毫秒。一次最多监听 256 条。发生变化时返回 URL 编码的键列表，超时返回空字符串。可运行测试中的 `test_long_poll` 查看完整示例。


## 集群和权限

- API 客户端使用 `Authorization: Bearer <角色令牌>`。网页使用登录 Cookie，修改操作还需 `X-Orbit: console`。如果两者同时提供，优先校验 Bearer。
- 默认读写当前节点所属的服务端集群。已登录的管理员可指定 `X-Orbit-Cluster` 选择同库的其他已注册集群。服务实例的 `clusterName` 表示服务所在机房或可用区，与这个 HTTP 头相互独立。
- `/api/overview` 按命名空间返回实例、当前配置正文与最近 100 条变更。节点、命名空间和集群列表按服务端集群返回。海量配置环境应按键使用配置读取接口，避免高频拉取全量快照。
- 账号来自环境变量，角色为 admin、writer 和 reader。writer 可管理实例与配置，reader 可读取和监听。admin 可额外管理命名空间、跨集群查看和写入。审计记录角色及节点，不保存配置正文、登录口令和连接字符串。
- 未认证 401，权限不足 403，未找到 404，版本冲突或删除非空命名空间 409，超大配置 413，登录限流 429，存储异常 503。配置写入超时后先读回修订号与内容，再决定是否重试。
