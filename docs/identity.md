# 给人和服务分配权限

**简体中文** · [English](identity.en.md)

[首页](../README.md) · [HTTP API](api.md) · [部署参数](settings.md) · [接口定义](openapi.yaml)

假设订单服务需要在 `shop` 空间续约自己的实例，同时读取 `limits` 配置。给它两条规则即可。它不能改配置，也看不到同组其他服务。需要追踪到具体操作人时，为每个人创建独立的 `person` 账号。

## 用一个命令行会话验证授权和撤销

示例在仓库根目录执行，使用 Bash、Python 3、curl 和 .NET 10 SDK。测试节点仅监听本机 18848 端口，使用临时 SQLite 目录。请在未设置其他 `Orbit__*` 参数的终端中执行，先完成 Release 构建。账号的密码只在创建或更换时返回一次，对应响应中的 `token` 字段。以下演示直接保存在进程内，结束后删除测试数据。

```bash
dotnet build src/Orbit/Orbit.csproj -c Release
(
  set -eu
  work=$(mktemp -d)
  export Orbit__AdminToken=$(python3 -c 'import secrets; print(secrets.token_hex(32))')
  export Orbit__DataDirectory="$work/data"
  export ASPNETCORE_URLS=http://127.0.0.1:18848
  dotnet src/Orbit/bin/Release/net10.0/Orbit.dll >"$work/server.log" 2>&1 &
  server=$!
  trap 'kill "$server" 2>/dev/null || true; wait "$server" || true; rm -rf "$work"' EXIT
  curl -fs --retry 30 --retry-connrefused --retry-delay 1 "$ASPNETCORE_URLS/health"
  python3 - <<'PY'
import base64, json, os
from urllib.error import HTTPError
from urllib.request import Request, urlopen

admin = os.environ["Orbit__AdminToken"]
base = os.environ["ASPNETCORE_URLS"] + "/api/v1"

def call(method, path, body=None, account=("admin", admin), expected=200):
    payload = None if body is None else json.dumps(body).encode()
    basic = base64.b64encode(":".join(account).encode()).decode()
    headers = {"Authorization": "Basic " + basic, "Content-Type": "application/json"}
    try:
        response = urlopen(Request(base + path, payload, headers, method=method), timeout=5)
    except HTTPError as error:
        response = error
    with response:
        assert response.status == expected, (path, response.status)
        print(method, path, response.status)
        return json.load(response)

scope = {"namespaceId": "shop", "group": "production"}
limits = dict(scope, key="limits", content="50", expectedRevision=0)
call("PUT", "/configs", limits)
issued = call("POST", "/accounts", {
    "username": "order-worker",
    "kind": "service",
    "grants": [
        dict(scope, resource="service", name="orders", access="write"),
        dict(scope, resource="config", name="limits", access="read")
    ]
}, expected=201)
worker = ("order-worker", issued["token"])
host = dict(scope, service="orders", ip="127.0.0.1", port=9000)
call("POST", "/instances", host, worker, 201)
call("POST", "/instances/heartbeat", host, worker)
value = call("GET", "/configs?namespaceId=shop&group=production&key=limits", account=worker)
assert value["content"] == "50"
call("PUT", "/configs", limits, worker, 403)
call("POST", "/instances", dict(host, service="billing"), worker, 403)
call("POST", "/accounts/order-worker/revoke", {"version": issued["account"]["version"]})
call("GET", "/overview", account=worker, expected=401)
PY
)
```

第一个 403 表示该账号只有配置读取权，第二个 403 表示服务名不匹配。撤销后再次调用返回 401。若改成 `kind: person`，可用账号名和密码登录控制台。服务账号只能调用接口。

## 如何填写授权

一条规则内的条件须全部命中。多条规则取并集，精确规则无法缩小另一条通配规则的范围。每个账号可以直接设置最多 64 条，不使用[角色](#用角色复用权限)时至少一条。同一目标只能出现一次，`approve` 可以另加一条。名称区分大小写。

| 字段 | 可用值 | 示例含义 |
| --- | --- | --- |
| `namespaceId` | 必须指定具体空间，不能是 `*` | `shop` 只涵盖这个空间 |
| `group` | 具体分组或单独的 `*` | `DEFAULT_GROUP` 只涵盖默认分组 |
| `resource` | `config`、`service` | 同名服务和配置分别授权 |
| `name` | 具体键名、服务名或单独的 `*` | `orders` 涵盖该服务全部可用区与端点，`orders-*` 只匹配字面值 |
| `access` | `metadata`、`read`、`approve`、`write` | 见下表 |

| 权限 | 配置 | 服务 |
| --- | --- | --- |
| `metadata` | 在列表或概览查看键名、格式、修订号和修改时间 | 不接受 |
| `read` | 在元数据基础上读取正文、历史、监听、导出和查看申请 | 分页列出、读取端点和发现 |
| `approve` | 在读取基础上批准、驳回和全量发布其他人的申请，不能修改配置 | 不接受 |
| `write` | 在读取基础上发布、删除、恢复、导入、提交申请。直写仍受审批策略限制 | 在读取基础上注册、修改、续约和注销 |

`overview.role` 取当前权限上限。只要一条规则有写权限，控制台就能看到 `writer`。没有写权限但能审批时为 `approver`。实际操作仍须逐资源校验。批量导入及监听逐键检查，任一越权即拒绝整个请求。概览与列表按权限筛选，服务目录先过滤再计数。动态账号省略概览的 `namespaceId` 时使用首条授权空间，其他业务 API 仍默认使用 `public`。授权绑定空间名称，删除空间后重新使用同名空间仍会匹配旧规则。回收空间时请同步移除授权。

## 用角色复用权限

多个人或多个应用需要相同的权限时，先把规则写进一个角色，再让账号使用它。以后只修改角色，所有使用它的账号一起生效。从 0.0.5 开始支持。

在控制台的 **账号与授权** 页面下方点击 **新建角色**，填写角色名和授权规则。新建或编辑账号时勾选需要的角色。也可以调用接口：

```json
POST /api/v1/roles
{
  "name": "order-editor",
  "description": "订单组修改配置",
  "grants": [
    {"namespaceId": "shop", "group": "*", "resource": "config", "name": "*", "access": "write"}
  ]
}
```

```json
POST /api/v1/accounts
{"username": "lin.chen", "kind": "person", "roles": ["order-editor"]}
```

- **规则取并集。** 一个账号可以同时使用最多 16 个角色，还可以另外添加自己的规则。同一资源以较大的权限为准。角色和单独授权合计最多 256 条。
- **修改立即生效。** 使用此角色的账号在所有节点上马上按新权限执行，包括查询、写入和已经建立的长连接。权限仍然足够的长连接不会中断。
- **密码不变，浏览器需要重新登录。** 应用不用更换密码。已经登录控制台的人会退出，重新登录后按新权限显示。
- **使用中的角色不能删除。** 返回 409 `role_in_use`。先在账号中解除此角色，再删除。
- **角色不能授予管理员权限。** 管理账号、角色和集群仍然只能使用 `admin`。

角色属于集群，不同集群的角色互不影响。每次新建、修改和删除都会记录到目标集群 `public` 空间的审计中。

## 设置审批人

让几个人用各自的账号审批，就不必共用 `admin` 的密码，申请和审计中也能看到是谁批准的。从 0.0.4 开始支持。

在控制台的 **账号与授权** 中新建个人账号，权限选择 **读取和审批**。也可以调用 `POST /accounts`：

```json
{
  "username": "lin.chen",
  "kind": "person",
  "grants": [
    {"namespaceId": "shop", "group": "*", "resource": "config", "name": "*", "access": "approve"}
  ]
}
```

- **只审批的人**只需要 `approve`。可以查看配置和申请，不能修改配置，也不能提交申请。
- **既修改又审批的人**需要为同一目标各加一条 `write` 和 `approve`。团队成员可以这样互相审批。
- **任何人都不能批准自己提交的申请**，包括 `admin`。
- `admin` 可以审批所有配置。`writer` 和只有 `write` 的账号不能审批。

要求所有修改都经过审批时，另外设置 [`Orbit__RequireApproval=true`](settings.md#认证授权与审批)。

## 管理员账号

管理员用户名固定为 `admin`，密码按以下顺序确定：

1. 设置了 `Orbit__AdminToken` 时，它的值就是密码。连接外部数据库的节点必须设置，各节点使用相同的值。
2. 没有设置且使用 SQLite 时，首次启动自动生成密码，写入启动日志，并保存在数据目录的 `admin-password` 文件中。以后启动会继续使用这个文件，不再输出密码。

更换管理员密码时，修改 `Orbit__AdminToken` 或 `admin-password` 文件的内容，再重启节点。密码须为 24 到 512 个非空白 ASCII 字符。删除文件后重启会生成新的密码。能读取这个文件的人都有管理权限，请保持文件仅服务端用户可读，备份数据目录时同样注意保护。

## 应用怎样提供账号和密码

为每个应用创建一个服务账号，再把用户名和密码交给应用：

| 接入方式 | 填写位置 |
| --- | --- |
| `OrbitHub.Extensions` | 环境变量 `OrbitClient__Username` 和 `OrbitClient__Password` |
| 其他 .NET 代码、Java、Go、Python、Node.js | 创建客户端时传入，见 [C# 客户端](client.md)和[其他语言的 SDK](sdks.md) |
| 直接调用 HTTP 接口 | 标准的 HTTP Basic 认证，例如 `curl -u "用户名:密码"` |
| 只能填写一个值的工具，例如 Prometheus | `Authorization: Bearer <密码>`，不需要用户名 |

用户名和密码须属于同一个账号，否则返回 401。

## 管理密码和会话

账号管理需要以 `admin` 身份登录。[关闭认证](settings.md#认证授权与审批)时不开放账号管理。动态账号归属目标集群，认证时只在实际接收请求的入口集群查找。已认证的管理员可用 `X-Orbit-Cluster` 管理同库其他集群。一个集群的账号无法在同库的其他集群使用。

| 路径（省略 `/api/v1`） | 输入 | 结果 |
| --- | --- | --- |
| GET `/accounts` | 无 | `items` 列出账号及当前 `version`，不返回密码或摘要 |
| POST `/accounts` | `username`、`kind`，以及 `grants` 或 `roles` | 201，返回 `account` 和密码 `token` |
| PUT `/accounts/{username}` | `version`、`enabled`、全部 `grants`，可选 `roles` | 替换授权，省略 `roles` 时保留原来的角色，返回新账号资料，旧浏览器票据立即作废 |
| POST `/accounts/{username}/rotate` | `version` | 返回 `account` 和新密码 `token`，旧密码及票据失效 |
| POST `/accounts/{username}/revoke` | `version` | 返回账号资料，密码及票据失效，保留授权 |
| GET `/roles` | 无 | `items` 列出角色、当前 `version` 和使用它的账号 |
| POST `/roles` | `name`、`grants`，可选 `description` | 201，返回新角色 |
| PUT `/roles/{name}` | `version`、全部 `grants`，可选 `description` | 替换说明和授权，使用它的账号一起更新 |
| DELETE `/roles/{name}` | 查询参数 `version` | 204。仍有账号使用时返回 409 |

账号名限 1 至 64 个小写 ASCII 字母、数字、点、下划线或连字符，以字母或数字开头。`admin`、`writer`、`reader` 是部署保留名。账号名、类型不可更改。保留禁用账号可避免复用名称混淆历史审计。账号变更均按版本比较，收到 409 时应重新读取并比对权限。

- **只改授权**时原密码仍可用，下一次请求按新权限判断。已通过授权的在途请求可能完成。
- **禁用**会清除密码摘要。重新启用后，`hasCredential` 仍为 false，须调用 `rotate` 才能使用。
- **浏览器会话**固定有效期为四小时。退出仅清除当前浏览器 Cookie。跨节点共享会话需配置相同的集群名、管理员密码和共享的 `Orbit__KeyDirectory`。每次请求都重新核对账号版本。更换管理员密码需同步更新各节点并重启，旧票据在已更新的节点失效。
- **审计**中，业务操作记录账号名。账号管理动作记录到目标集群的 `public` 空间，可从 `GET /api/v1/audit?namespaceId=public` 查询。使用部署角色时只能追溯到该角色。可选的 `Orbit__WriterToken` 和 `Orbit__ReaderToken` 覆盖整个入口集群，按团队隔离时应移除这些共享角色。
- **交付密码**时使用受保护的通道，密码只显示一次。密码由服务端用 32 个随机字节生成，不能自己指定，数据库仅保存 SHA-256 摘要。账号资料和审计不保存密码。恢复较旧的数据库备份也会恢复当时的授权与摘要，重新开放流量前应复核停用记录并更换受影响账号的密码。

## 实现与回归

[资源匹配](../src/Orbit.Domain/Identity/Permissions.cs)定义权限语义，[身份用例](../src/Orbit.Application/Identity/IdentityService.cs)处理签发与会话版本，[Dapper 仓储](../src/Orbit.Infrastructure/Identity/IdentityStore.cs)在同一事务内变更账号、角色并记录审计，[请求中间件](../src/Orbit/Security/ScopeMiddleware.cs)负责身份和集群选择。构建 Release 后运行 `python3 tests/identity.py`，三个测试进程会检查跨节点改权、角色变更对查询、写入和长连接的影响、跨集群隔离、并发版本冲突及授权后的分页总数。
