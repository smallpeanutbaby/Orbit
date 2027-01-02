# 本地应急文件

**简体中文** · [English](override.en.md)

[服务发现](discovery.md) · [C# 客户端](client.md) · [其他语言的 SDK](sdks.md) · [运行手册](operations.md)

Orbit 完全不可用，或者其中的地址、配置有误又不能马上改正时，运维可以在一个 JSON 文件中写入服务地址和配置。打开文件中的开关后，应用在一两秒内改用文件中的内容，不用重启，也不用改代码。关闭开关后恢复使用 Orbit。

平时不需要它。与 Orbit 断线时，应用本来就会沿用最后收到的内容。下面几种情况才用得上：

- Orbit 停机时间较长，期间有实例换了地址。
- Orbit 停机期间需要启动新的应用，又没有[离线快照](#与其他保护的关系)。
- 需要让一个应用马上改用指定的地址或配置，不影响其他应用。

## 设置文件路径

| 接入方式 | 设置 |
| --- | --- |
| `AddOrbit` | 配置项 `"OrbitClient": { "OverrideFile": "/etc/orders/orbit-override.json" }` |
| C# 客户端 | `new OrbitClient(...) { Overrides = new OverrideFile("/etc/orders/orbit-override.json") }` |
| Java | `OrbitClient.builder(...).overrideFile(Path.of("/etc/orders/orbit-override.json"))` |
| Go | `orbit.Options{OverrideFile: "/etc/orders/orbit-override.json"}` |
| Python | `OrbitClient(..., override_file="/etc/orders/orbit-override.json")` |
| Node.js | `new OrbitClient({..., overrideFile: '/etc/orders/orbit-override.json'})` |

没有设置路径时不使用这个功能。文件可以暂时不存在，之后出现时自动读取。.NET 需要 OrbitHub.Client 0.0.3 或更高版本。

## 文件格式

各种语言使用相同的格式。

```json
{
  "enabled": true,
  "services": [
    {
      "namespaceId": "public",
      "group": "DEFAULT_GROUP",
      "service": "orders-api",
      "instances": [
        { "ip": "10.0.0.11", "port": 8080 },
        { "ip": "10.0.0.12", "port": 8080, "weight": 2, "zone": "hz", "metadata": { "version": "2" } }
      ]
    }
  ],
  "configs": [
    { "key": "payment.json", "content": { "timeoutSeconds": 5 } },
    { "key": "orders.yaml", "format": "yaml", "content": "pageSize: 20\n" }
  ]
}
```

| 字段 | 省略时 | 说明 |
| --- | --- | --- |
| `enabled` | `false` | 开关。为 `false` 时不使用文件中的任何内容 |
| `namespaceId`、`group` | `public`、`DEFAULT_GROUP` | 服务或配置所在的范围。**与客户端设置的默认命名空间无关**，不在 `public` 中的须写明 |
| `service` | 必填 | 服务名 |
| `instances` | 必填 | 全部实例。空数组表示没有可用的实例 |
| `ip`、`port` | 必填 | 实例地址 |
| `weight`、`zone`、`metadata` | `1`、`DEFAULT`、空 | 含义与注册实例时相同。权重为 0 的实例不接收流量 |
| `key` | 必填 | 配置键 |
| `content` | 必填 | 配置正文。JSON 配置可以直接写成对象或数组 |
| `format` | 见说明 | 正文为字符串时必填，须与 Orbit 中的格式相同。正文为对象或数组时固定为 `json` |

文件使用 UTF-8 编码，最大 16 MiB。没有用到的字段会忽略，可以用来写备注。

## 使用步骤

**1. 提前准备。** 把文件和应用一起部署，`enabled` 写 `false`。应用启动时会检查全部内容，文件有错误会终止启动并指出位置，不会等到故障时才发现。

下面的脚本在 Orbit 正常时生成文件，需要 `curl` 和 `jq`。可以定时运行，让文件保持最新。账号只需要读取权限。

```bash
base=http://127.0.0.1:8848
auth="用户名:密码"
ns=public
group=DEFAULT_GROUP

service() {
  curl -fsS -u "$auth" -G "$base/api/v1/services/instances" -d availableOnly=true \
    --data-urlencode "namespaceId=$ns" --data-urlencode "group=$group" --data-urlencode "service=$1" |
    jq --arg ns "$ns" --arg group "$group" --arg name "$1" '{namespaceId: $ns, group: $group, service: $name,
      instances: [.items[] | {ip, port, weight, zone, metadata: (.metadata | del(."orbit.registration"))}]}'
}

config() {
  curl -fsS -u "$auth" -G "$base/api/v1/configs" \
    --data-urlencode "namespaceId=$ns" --data-urlencode "group=$group" --data-urlencode "key=$1" |
    jq '{namespaceId, group, key, format, content}'
}

# 列出这个应用要用的服务和配置。任何一项读取失败时都不改动原来的文件。
set -e -o pipefail
services=$(service orders-api; service payment-api)
configs=$(config payment.json)
jq -n --argjson services "$(jq -s . <<<"$services")" --argjson configs "$(jq -s . <<<"$configs")" \
  '{enabled: false, services: $services, configs: $configs}' > orbit-override.json.new
mv orbit-override.json.new orbit-override.json
```

文件中的配置是明文。包含密码时，只允许应用的账号读取这个文件。

**2. 打开开关。** 用定时任务生成文件的，先停掉定时任务，否则下次运行会关闭开关。核对文件中的地址，把 `enabled` 改为 `true`。建议像上面的脚本那样先写到临时文件，再用 `mv` 替换。

**3. 确认已经生效。** 应用日志中出现「正在使用本地应急文件」，并写明服务和配置的数量。每个应用实例都要确认。

**4. 恢复。** Orbit 恢复后，先在控制台确认**实例已经重新注册、数量正常**，再把 `enabled` 改为 `false`。应用日志中出现「本地应急文件已经关闭」。

在 Kubernetes 中，可以把 ConfigMap 作为目录挂载到 Pod，修改 ConfigMap 后文件自动更新，通常要等一两分钟。**用 `subPath` 挂载的文件不会自动更新。**

## 打开后的行为

- **只替换列出的内容。** 没有列出的服务和配置仍然来自 Orbit。
- **读取和监听都有效。** 包括查询实例、按模式监听、`HttpClient` 集成、`IConfiguration`、YARP 和 Ocelot。
- **写入不受影响。** 注册、发布、删除、长轮询和管理接口仍然访问 Orbit。
- **应用能分辨来源。** 文件中的配置带有标记，C# 为 `IsLocal`，Java 和 Python 为 `local`，Go 为 `Local`，Node.js 为 `local`。它的修订号由内容计算，不能用于更新或删除。
- **关闭后立即恢复。** 监听在后台保持与 Orbit 的连接，关闭开关后马上通知最新内容。此时 Orbit 仍未恢复的，运行中的应用使用断线前的内容。一直没有连上过 Orbit 的应用继续使用文件中的内容，不会变成空列表。
- **文件写坏时保持原样。** 连续两次读到相同的错误内容，才写入一条错误日志。写到一半的文件不会生效。删除文件与关闭开关的效果相同。

## 与其他保护的关系

| 保护 | 何时起作用 | 内容从哪里来 |
| --- | --- | --- |
| 断线保留 | 自动，应用正在运行 | 最后收到的内容 |
| 离线快照，[C#](client.md#可选的离线快照)、[其他语言](sdks.md#离线快照) | 自动，应用启动时连不上 Orbit | 之前加密保存的内容 |
| 推空保护，[C#](client.md#推空保护)、[其他语言](sdks.md#推空保护) | 自动，实例列表突然变空 | 最后一份不为空的列表 |
| 本地应急文件 | **手动**，由运维打开 | 运维写入的内容，优先于以上三项 |
