# 配置发布与恢复

**简体中文** · [English](releases.en.md)

[跨环境克隆与容量限制](capacity.md) · [在线监听者](streams.md)

![控制台中的灰度申请和正文差异](images/canary.png)

先选一条发布路径。直接发布适合单人开发。上线需要复核时，启用 `Orbit__RequireApproval=true`，由一人提交、另一人批准。两个入口共用配置键、版本校验和审计，稳定版与灰度版共用读取和监听接口。

## 试一次 20% 灰度

以下示例需要 Bash、.NET 10 SDK、curl、jq 和 OpenSSL，使用仓库根目录下的代码以及独立的临时数据库。为便于体验，示例在一个终端中切换两个账号。团队部署时为每个人开通个人账号。提交者需要目标配置的写权限，审批人需要[审批权限](identity.md#设置审批人)。

```bash
set -euo pipefail
export Orbit__DataDirectory="$(mktemp -d)"
export Orbit__AdminToken="$(openssl rand -hex 32)"
export Orbit__WriterToken="$(openssl rand -hex 32)"
export Orbit__ConfigKeys="$(openssl rand -base64 32)"
export Orbit__RequireApproval=true
base=http://127.0.0.1:18848
api="$base/api/v1/configs"
dotnet build src/Orbit -c Release
dotnet src/Orbit/bin/Release/net10.0/Orbit.dll --contentRoot "$PWD/src/Orbit" --urls "$base" &
pid=$!
trap 'kill "$pid" 2>/dev/null || true' EXIT
curl -fsS --retry 60 --retry-connrefused --retry-delay 1 "$base/health"
writer() { curl -fsS -H "Authorization: Bearer $Orbit__WriterToken" "$@"; }
admin()  { curl -fsS -H "Authorization: Bearer $Orbit__AdminToken" "$@"; }
```

第一步，创建 `public / DEFAULT_GROUP / checkout`。`expectedRevision=0` 要求当前键不存在。首次创建不设灰度比例，审批通过后所有客户端可读。

```bash
first=$(writer "$api/releases" --json \
  '{"key":"checkout","format":"json","content":"{\"limit\":10}","expectedRevision":0}' |
  jq -er .id)
admin "$api/releases/$first" | jq .
admin -X POST "$api/releases/$first/approve" | jq .status
revision=$(writer "$api?key=checkout" | jq -er .revision)
```

第二步，将上限改到 20，让 20% 的客户端先试用。`clientId` 取应用分配的稳定标识，同一客户端在读取和监听时使用同一个值。没有标识和标签的请求始终读稳定版。

```bash
edit=$(jq -nc --argjson rev "$revision" \
  '{key:"checkout",format:"json",content:"{\"limit\":20}",expectedRevision:$rev,percentage:20}')
id=$(writer "$api/releases" --json "$edit" | jq -er .id)
admin "$api/releases/$id" | jq .
admin -X POST "$api/releases/$id/approve" | jq .status
writer "$api?key=checkout" | jq .
writer "$api?key=checkout&clientId=shop-01" | jq .
writer "$api/watch" --json "$(jq -nc --argjson rev "$revision" \
  '{clientId:"shop-01",items:[{key:"checkout",revision:$rev}],timeoutMs:0}')" | jq .
```

`shop-01` 可能落在任意一组。若它仍读到 10，监听会返回 `{"changes":[]}`。若读到 20，监听会返回候选修订号。灰度比例的分母是哈希桶数量，少量实例的实际比例会有偏差。

第三步，确认效果后全量发布。若决定放弃，在执行 `promote` 之前改用 `writer -X POST "$api/releases/$id/cancel"`。已放量的配置需从历史提交新申请回滚。

```bash
admin -X POST "$api/releases/$id/promote" | jq .status
writer "$api?key=checkout" | jq .
writer "$api/history?key=checkout" | jq '.items[] | {revision, content}'
```

临时宿主随 Bash 退出而停止。重新打开该数据库需要保留原密钥。以上随机值只用于这一次演练。

## 指定 IP 或标签

想让某几台机器或某个地区先用新版本，可以在申请中用 `targets` 指定它们。以下接着前面的示例，让 `10.0.3.0/24` 网段和杭州的测试客户端先读到 30。

```bash
revision=$(writer "$api?key=checkout" | jq -er .revision)
edit=$(jq -nc --argjson rev "$revision" '{key:"checkout",format:"json",content:"{\"limit\":30}",expectedRevision:$rev,
  targets:{ips:["10.0.3.0/24"],labels:{region:["hz"],env:["test"]}}}')
id=$(writer "$api/releases" --json "$edit" | jq -er .id)
admin -X POST "$api/releases/$id/approve" | jq .status
writer "$api?key=checkout&labels=region=hz,env=test" | jq .content
writer "$api?key=checkout&labels=region=sh,env=test" | jq .content
writer -X POST "$api/releases/$id/cancel" | jq .status
```

| 规则 | 说明 |
| --- | --- |
| IP | `ips` 中填写 IP 或 CIDR 网段，最多 100 个，支持 IPv6。网段须写起始地址，例如 `10.0.3.0/24` |
| 标签 | `labels` 中每个标签名对应一组可接受的值。列出多个标签名时，客户端须全部满足 |
| 两者的关系 | IP 或标签满足其一就命中 |
| 与比例同时使用 | 指定的客户端一定命中，`percentage` 再从其余带 `clientId` 的客户端中选取。指定了 `targets` 时比例默认为 0，可设为 0 到 99 |
| 参与条件 | 请求须带 `clientId` 或 `labels`。两者都没有时始终读取稳定版，IP 匹配也不会命中 |

标签由客户端自己声明。在 `appsettings.json` 或环境变量中为应用设置，例如 `OrbitClient__Labels__region=hz`，写法见[宿主接入](hosting.md#连接设置)。标签和 `clientId` 都不能用来限制访问，敏感配置请使用[授权](identity.md)。

**按 IP 匹配前，先确认服务端看到的是客户端的真实地址。** 请求经过反向代理或负载均衡时，须[登记代理地址](operations.md#通过-https-反向代理访问)，否则看到的是代理的 IP。客户端在 NAT 之后时，看到的是 NAT 的出口地址，这种情况请改用标签。

## 同时灰度多个版本

同一个配置最多可以同时灰度 10 个版本，例如让测试机先用新方案 A，再让 20% 的普通客户端试用方案 B。从 0.0.5 开始支持。

提交灰度申请时用 `priority` 设置判断顺序，范围 1 到 100，默认 50。客户端从数值大的开始逐个判断，使用第一个命中的版本，都没有命中时读取稳定版。数值相同时，后提交的先判断。

以下接着前面的示例，两个申请的内容和范围不同：

```bash
revision=$(writer "$api?key=checkout" | jq -er .revision)
for body in \
  '{"content":"{\"limit\":40}","priority":80,"targets":{"labels":{"env":["test"]}}}' \
  '{"content":"{\"limit\":50}","percentage":20}'; do
  edit=$(jq -nc --argjson rev "$revision" --argjson body "$body" '{key:"checkout",format:"json",expectedRevision:$rev} + $body')
  id=$(writer "$api/releases" --json "$edit" | jq -er .id)
  admin -X POST "$api/releases/$id/approve" | jq '{id, status, priority}'
done
writer "$api?key=checkout&labels=env=test" | jq .content
```

- **比例使用同一组客户端计算。** 10% 总是包含在 30% 之内。10% 的优先级较高时，它得到 10%，另一个得到剩下的 20%。结束前者后，这 10% 的客户端改用后者，其他客户端不变。
- **不会有客户端命中的组合会被拒绝。** 例如已有 20% 的灰度时，再批准一个优先级更低的 10%。批准时返回 409 `config_canary_active`，并说明与哪个申请冲突。
- **全量发布其中一个后，其他灰度自动结束。** 它们基于原来的稳定版，内容可能已经不适用。状态变为 `cancelled`，审计记录执行全量发布的人。仍要继续试用时，请基于新的稳定版重新提交。
- **撤销其中一个不影响其他灰度。** 只要还有灰度，就不能直接发布、恢复或删除这个配置，也不能批准全量申请。

## 版本和审批规则

- 一个配置键由 `namespaceId`、`group`、`key` 三部分组成，前两项缺省为 `public` 和 `DEFAULT_GROUP`。不同服务端集群的数据互相隔离。
- 稳定版修订号由数据库分配。写入时，正数要求当前修订匹配，零要求当前没有生效版本。直接发布可省略条件，申请和找回必须显式提供。内容和格式相同时直接发布不新增修订。
- `percentage` 接受 1 到 100 的整数，默认 100。1 到 99 以及 `targets` 只适用于更新既有配置。提交时检查基线，复核和全量发布时在命名空间写锁内重查。基线过期返回 409，先撤销或驳回旧申请，再对最新版本重提。
- 灰度期间同一键可以[再批准其他灰度](#同时灰度多个版本)，不能直接发布、恢复或删除。通过审核但尚未放量的候选不会进入稳定版历史。撤销会让命中的客户端回到原修订。
- 所有节点用同一组命名空间、分组、键名和客户端标识进行分桶。标识去掉首尾空白，限 1 至 200 个字符，不允许控制字符。不要把客户端标识和标签当成权限凭据。
- 监听游标按相等性比较。灰度游标为 `2^52 + 申请编号`，撤销和放量后可能减小。收到通知后重新读取，保存读取得到的修订号。监听中 `0` 表示当前已删除或从未存在。
- 强制审批默认关闭。开启后，所有直接写入、删除、导入和恢复均返回 409，管理员也须提交申请，再由另一位审批人批准。所有访问同一业务库的入口应统一启用此设置。单机匿名模式下只有一个本机身份，无法完成独立复核。

| 初始状态 | 操作 | 身份 | 结果 |
| --- | --- | --- | --- |
| 无 | 提交 | 目标键的写入者 | `pending` |
| `pending` | `approve` | 作者以外的审批人 | 低于 100% 或指定了 `targets` 时进入 `canary`，否则 `published` |
| `pending` | `reject` | 作者以外的审批人 | `rejected` |
| `pending` | `cancel` | 作者 | `cancelled` |
| `canary` | `promote` | 作者以外的审批人 | `published` |
| `canary` | `cancel` | 作者或原审核人 | `cancelled` |

审批人是 `admin`，或对该配置有 [`approve` 权限](identity.md#设置审批人)的账号。

## 找回已删除的配置

当前键删除后，`GET /configs` 返回 404。删除列表显示删除标记的修订号，不能把它当作正文版本。先查历史，选出含正文的源修订。每个键仅保留最近 30 次稳定版变更，删除标记占用其中一个位置。

以下使用前面创建的 `writer`、`admin` 和 `api`。先通过审批删除，再取出最近的正文。

```bash
rev=$(writer "$api?key=checkout" | jq -er .revision)
deletion=$(writer "$api/releases" --json "$(jq -nc --argjson rev "$rev" \
  '{key:"checkout",delete:true,expectedRevision:$rev}')" | jq -er .id)
admin -X POST "$api/releases/$deletion/approve" | jq .status
writer "$api/list?deleted=true&key=checkout" | jq .
sourceRow=$(writer "$api/history?key=checkout" | jq -ec '.items[0]')
```

强制审批开启时，将源版本的正文和格式作为新申请提交。审核之前若其他人已重建该键，零版本条件会阻止覆盖。

```bash
body=$(jq -c '{namespaceId,group,key,format,content,expectedRevision:0}' <<<"$sourceRow")
restore=$(writer "$api/releases" --json "$body" | jq -er .id)
admin -X POST "$api/releases/$restore/approve" | jq .status
```

允许直接写入时，可在删除后改用 `POST /restore`，请求体例如 `{"key":"checkout","revision":7,"expectedRevision":0}`。其中 7 替换为历史中的来源修订。也可把仍存在的配置恢复到旧值，此时将 `expectedRevision` 设为当前生效的稳定版修订。

## 批量导入导出

控制台按目标空间、元数据、正文转义和修订条件计算 UTF-8 请求字节数。一次最多 100 条、1 MiB。导出预览会把超限的页面按原顺序拆成多个 JSON 文件。目标空间名称变长时，导入前可能需要再拆分。每个文件需要单独确认，事务边界是单次请求。单条转义后仍超限的文件只能留作备份。

HTTP 调用方需自行控制每批大小。导入按条目顺序检查容量，空间接近上限时先缩小已有配置，再扩充其他配置。

`GET /export` 按修订号降序输出调用者有正文读取权限的稳定版。每页最多 100 项，响应头 `X-Orbit-Total` 和 `X-Orbit-Page` 指示总数和页码。导出期间若有写入，跨页结果可能移动。需要一致的完整备份时请使用数据库备份流程。

```bash
umask 077
writer "$api/export?namespaceId=public&page=1&pageSize=50" \
  -D export.headers -o checkout.json
jq '.namespaceId="staging"' checkout.json > staging.json
```

在允许直接发布的目标环境，使用有对应权限的账号执行 `writer "$api/import" --json @staging.json`。导出文件带有 `expectedRevision: 0`，导入时省略该字段也按零处理，重复导入到已有同名配置的空间会被拒绝。要覆盖时，为各条目填写目标环境的最新修订号。导出文件含明文，请限制文件权限并及时移除。

单批仅允许同一空间的 1 到 100 个不同的键。任一项格式错误、越权、基线过期或遇到灰度，整批不落库。成功返回 `{"imported":2}`，计数包括无变化的条目。单条配置限 256 KiB UTF-8，请求体总计上限 1 MiB，JSON 转义也占空间。大文件请减小页长，按字节大小拆批。

## 路由速查

所有路径相对 `/api/v1/configs`。读取单个配置、历史和监听需要正文权限。列表先应用授权再计数和分页，元数据权限不能换取正文。请求体使用 JSON。

| 方法与路径 | 输入 | 成功结果 |
| --- | --- | --- |
| `GET /list` | `namespaceId`、`group`、`key`、`deleted`、`page`、`pageSize` | `{total,items}`，分组精确匹配，键名按子串查找。默认只列生效键，每页 50 项，最多 100 项 |
| `GET` 根路径 | 配置键和可选 `clientId`、`labels` | `{namespaceId,group,key,format,content,revision,modifiedAt}` |
| `PUT` 根路径 | 配置键、`content`、可选 `format` 和 `expectedRevision` | 发布后的稳定版 |
| `DELETE` 根路径 | 查询参数为配置键、可选 `expectedRevision` | 204 |
| `POST /watch` | `{items:[{key,namespaceId,group,revision}],timeoutMs,clientId,labels}` | `{changes}`，1 到 256 项，最长等待 30 秒 |
| `GET /history` | 配置键 | `{items}`，按修订倒序列出正文，忽略删除标记 |
| `POST /restore` | 配置键、`revision`、`expectedRevision` | 恢复后的稳定版 |
| `POST /releases` | 配置键、`expectedRevision`、正文和格式或 `delete:true`，可选 `percentage`、`targets` | 含申请编号和正文的申请详情 |
| `GET /releases` | `namespaceId`，可选 `before` 为上一页末项编号 | `{items}`，按编号倒序，最多 50 项，无正文 |
| `GET /releases/{id}` | `namespaceId` | 含正文的申请详情 |
| `POST /releases/{id}/{action}` | 查询参数 `namespaceId`，无请求体。操作见审批表 | 更新后的申请详情 |
| `GET /export` | `namespaceId`、`group`、`key`、`page`、`pageSize` | `{namespaceId,items}`，默认每页 100 项 |
| `POST /import` | `{namespaceId,items:[{key,group,format,content,expectedRevision}]}` | `{imported}` |

正文允许空字符串，不允许空字符。`json` 按严格 JSON 解析并拒绝重复属性。`yaml` 使用事件流检查语法，集合深度上限 64 层。`xml` 必须为完整文档，禁用 DTD。`properties` 检查 Unicode 转义。`text` 与 `html` 作为原始文本处理。解析后保留原始换行和空白。业务字段类型、必填字段和取值范围由消费方验证。

## 存储密钥和轮换

`Orbit__ConfigKeys` 接受逗号分隔的 Base64 密钥，每个解码后必须恰好 32 字节。第一项用于新写入，其余用于旧数据解密。推荐由部署系统的密钥管理服务注入。未配置时新库默认明文。启用后，稳定版、历史和审批正文均使用 AES-256-GCM 存储，数据库只保留密钥指纹及解密所需的随机 nonce 和认证标签。

1. 先备份数据库与原密钥，暂停写入并停止使用旧密钥配置的节点。不要在服务中同时使用两个不同顺序的密钥环。
2. 首次加密时只提供新密钥。轮换时将新密钥放在旧密钥之前，如 `Orbit__ConfigKeys="$newKey,$oldKey"`。先启动一个节点，等待 `/health` 返回 200。启动迁移仅处理本节点所在服务端集群，每批最多 32 条，在迁移事务内重写未使用首密钥的记录。
   - **历史版本很多时，这一步需要几分钟**，期间节点不监听端口，[实测时间](performance.md#大数据量)供参考。使用 Kubernetes 时先调大 `startupProbe` 的等待时间，否则节点会在完成前被重启，每次都从头开始。
   - 只有首次启用和更换首个密钥时才需要重写。密钥没有变化时，启动不会重新检查历史版本。
3. 核对旧版本、待审申请和当前值均可读取，修订号未变。共享数据库的其他集群也需分别完成迁移。启用跨集群管理时，所有入口应可读取目标集群的密钥。
4. 其他节点使用同一密钥环启动。迁移完成且确认无旧写入方后，从在线配置移除旧密钥。旧备份仍需要旧密钥，将两者分开保管。密钥缺失时恢复原密钥环后再启动。

加密覆盖当前业务表的正文。命名空间、分组、键名、审批人、审计和时间仍可见。数据库日志、备份、导出文件和 SDK 本地快照应分别管理。启用加密不会擦除这些副本，也不能替代传输加密和逐键授权。

## 回归验证

```bash
dotnet restore Orbit.slnx --locked-mode -m:1
dotnet build Orbit.slnx --no-restore -c Release -m:1
dotnet test tests/Orbit.UnitTests --no-build -c Release --filter FullyQualifiedName~Configuration
python3 -B tests/releases.py
```

[真实进程测试](../tests/releases.py) 覆盖双节点同时审批、审批人账号、按比例和按 IP、标签命中灰度、多个灰度的优先级、撤销与放量、版本冲突、权限过滤、批量事务回滚、删除找回、存量加密、密钥轮换与密文完整性。默认使用临时 SQLite。显式选择外部测试库时略过直接检查 SQLite 文件的用例。
