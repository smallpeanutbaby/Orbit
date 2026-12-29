# Orbit 0.1.0

Orbit（轨道）是用 C# 和 ASP.NET Core 10 开发的单机服务注册与配置中心。它实现了部分 [Nacos v1 HTTP 接口](https://nacos.io/en/docs/v1/open-api/)，中文控制台、服务端和 SQLite 存储在同一个进程里运行。可用来做本机开发、联调和学习。

## 先试一次

源码包需要 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)。解压后进入含有 `Orbit.slnx` 的目录，执行以下命令。首次启动会从 NuGet 还原依赖。

```sh
dotnet run --project src/Orbit
```

打开 [http://127.0.0.1:8848](http://127.0.0.1:8848)。保持服务端终端打开。首次进入时列表为空。

1. 点 **注册实例**，输入 `order-service`，保留默认 IP 和端口，提交后展开服务。点击 **编辑** 可修改权重、元数据和启用状态。
2. 在 **配置中心** 新建 `orders.yaml`，选 `yaml` 类型，写入 `pageSize: 20` 并发布。改成 `pageSize: 50` 再发布一次。
3. 点 **历史**，选第一版，再点 **恢复此版本**。恢复会生成一条新记录，可继续查看原先的版本。
4. 回到服务列表，点击右上角的加号切换命名空间。不同命名空间内同名服务和配置互不影响。
5. 按 Ctrl+C 停止服务。再次启动后，配置和持久实例仍在。

如果下载的是独立运行包，请先解压，在其中运行 `dotnet Orbit.dll`。它只需要 **ASP.NET Core Runtime 10**，也可以用 .NET 10 SDK。两个包都默认使用 8848 端口，选一个启动即可。

## 用 C# 客户端联调

保持 Orbit 运行，在源码根目录新开一个终端，任选一种方式运行示例。

```sh
# 单次注册、发布、读取、发送心跳、发现实例，随后清理演示数据
dotnet run --project examples/DemoClient

# 持续发送心跳，直到按 Ctrl+C
dotnet run --project examples/DemoClient -- --watch
```

持续模式会打印一个随机的 `demo-...` 命名空间。控制台刷新后选中它，可以看到服务和配置。示例只登记一个地址，不会在 18080 端口启动业务网站。若服务端端口改变，可通过环境变量 `ORBIT_URL` 设置示例客户端的地址。

## HTTP 快速验证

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
| GET | `/health` | 进程健康检查 |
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
- 服务列表由实例推导。移除最后一个实例后，服务从列表消失。命名空间列表同样从现有实例和当前配置中生成。

### 配置

配置由 `tenant + group + dataId` 定位，`tenant` 与控制台的命名空间 ID 对应。内容用 `content` 传递，最大 256 KiB。类型支持 text、json、properties、yaml、xml、html，仅作为标记，不解析或执行内容。GET 响应头包含 `Content-MD5` 和 `X-Config-Revision`。不存在时返回 404。

- 发布或删除时可传 `expectedRevision`。0 要求当前配置不存在，正数要求当前版本一致，冲突返回 409。省略时无条件写入。控制台默认执行版本检查。重复发布相同内容和类型不会生成新版本。
- 版本号由数据库全局递增。每个配置键保留最近 30 次变更，含删除标记。删除后当前内容不可读，但旧内容可能仍在历史中。可通过历史接口找回旧版本再发布。
- 长轮询使用表单字段 `Listening-Configs`。每条记录按 dataId、group、内容 MD5、可选 tenant 的顺序排列。字段分隔为字符 0x02，记录以 0x01 结束。首次监听的 MD5 可为空。请求头 `Long-Pulling-Timeout` 单位为毫秒。一次最多监听 256 条。发生变化时返回 URL 编码的键列表，超时返回空字符串。可运行测试中的 `test_long_poll` 查看完整示例。

## 环境与存储

| 环境变量 | 默认值 | 作用 |
| --- | --- | --- |
| `ASPNETCORE_URLS` | `http://127.0.0.1:8848` | 只允许本机 HTTP 地址 |
| `Orbit__DataDirectory` | `data` | 相对应用内容根目录的路径，也可填绝对路径 |
| `Orbit__UnhealthyAfterMs` | 15000 | 临时实例健康超时，至少 300 毫秒 |
| `Orbit__ExpireAfterMs` | 30000 | 临时实例过期时间，须大于健康超时 |

通过源码启动时默认数据放在 `src/Orbit/data`，通过运行包启动时放在运行包的 `data` 目录。每个目录只能由一个进程使用。备份前请停止应用，复制整个数据目录。升级或更换包前请保留原有数据目录。避免把数据目录放在 wwwroot 内。

Orbit 0.1 面向可信的本机开发环境。没有账户、权限控制、传输加密或配置加密。同一台机器上的其他进程可以读写配置，避免放入生产密钥。不要通过代理对外开放。当前未实现集群复制、Raft、gRPC、官方 SDK 全量兼容、主动探活或推送订阅。请按此处列出的接口接入。

## 开发与测试

```sh
dotnet build Orbit.slnx -c Release
python3 tests/integration.py
dotnet publish src/Orbit/Orbit.csproj -c Release --no-self-contained -p:UseAppHost=false -o artifacts/Orbit
```

测试仅额外使用 Python 3.10+ 标准库。每组测试用独立的临时目录和本机端口运行真实服务。Windows 上可使用 `py -3 tests/integration.py`。

| 源码 | 职责 |
| --- | --- |
| `src/Orbit/Program.cs` | 启动、本机访问限制、异常响应和依赖注入 |
| `Models.cs`、`Inputs.cs` | 数据模型、参数解析和校验 |
| `Registry.cs`、`NamingApi.cs` | 注册表、租约、心跳、发现接口 |
| `ConfigCenter.cs`、`ConfigApi.cs` | 版本控制、变更通知、配置与控制台 API |
| `Storage.cs` | SQLite 事务、历史清理及持久实例 |
| `wwwroot/` | 原生 HTML、CSS 和 JavaScript 后台，无前端打包步骤 |
| `examples/DemoClient/` | C# HttpClient 调用示例 |
| `tests/integration.py` | 服务端黑盒测试 |
