# 用 .NET 10 接入 Orbit

[项目首页](../README.md) · [HTTP API](api.md) · [多节点部署](../deploy/README.md) · [测试说明](testing.md)

[Orbit.Client](../src/Orbit.Client/OrbitClient.cs) 通过 JSON 访问 Orbit。SDK 无第三方包依赖，服务发现和配置管理共用同一组节点、连接池与 Bearer 凭据。以下命令从仓库根目录运行。

## 先启动演示

安装 .NET 10 SDK，在第一个终端运行本机服务。

```sh
dotnet restore Orbit.slnx --locked-mode
dotnet run --project src/Orbit
```

在另一个终端启动[示例程序](../examples/DemoClient/Program.cs)。

```sh
dotnet run --project examples/DemoClient -- --watch
```

记下第一行的 `demo-...` 命名空间。收到“心跳成功，发现 1 个健康实例”后，在[本机控制台](http://127.0.0.1:8848)切换到该空间，应该能看到服务 `demo-orders` 和配置 `orders.json`。示例只注册业务地址，没有在 18080 端口启动业务进程。

保留两个进程，继续下面的只读示例。验证完成后按 Ctrl+C 退出演示。程序尝试注销原实例并删除本次发布的配置。已被其他操作者修改的配置会保留。去掉 `-- --watch` 可运行一轮后自动清理。

## 发现实例、读取和监听配置

将以下代码保存到仓库根目录的 `OrbitRead.cs`。开头的 `#:` 指令引用客户端项目，并让单文件程序使用 SDK 所需的反射式 JSON 序列化。普通 .NET 10 控制台项目可参考 [DemoClient.csproj](../examples/DemoClient/DemoClient.csproj) 添加项目引用，再去掉这几行指令。

```csharp
#:project ./src/Orbit.Client/Orbit.Client.csproj
#:property PublishAot=false
#:property JsonSerializerIsReflectionEnabledByDefault=true
using System.Net;
using Orbit.Client;
using Orbit.Client.Configuration;

var ns = args.FirstOrDefault() ?? "public";
var addresses = Environment.GetEnvironmentVariable("ORBIT_URL") ?? "http://127.0.0.1:8848";
var nodes = addresses.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
    .Select(value => new Uri(value, UriKind.Absolute));

using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
{
    Timeout = TimeSpan.FromSeconds(15)
};
var orbit = new OrbitClient(http, nodes, Environment.GetEnvironmentVariable("ORBIT_TOKEN"));
using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(40));
var ct = budget.Token;

var hosts = await orbit.Services.DiscoverAsync("demo-orders", ns, ct: ct);
Console.WriteLine($"可用实例数 {hosts.Count}");

var key = new ConfigKey("orders.json", ns);
try
{
    var value = await orbit.Configs.GetAsync(key, ct);
    Console.WriteLine($"当前版本 {value.Revision}，正文长度 {value.Content.Length}");
    Console.WriteLine("等待 10 秒，可在控制台修改一次配置。");

    var updates = await orbit.Configs.WatchAsync([new ConfigCursor(key, value.Revision)], 10_000, ct);
    if (updates.Count == 0)
        Console.WriteLine("等待结束，配置未变化。");
    else if (updates[0].Deleted)
        Console.WriteLine("配置已删除。");
    else
    {
        var latest = await orbit.Configs.GetAsync(key, ct);
        Console.WriteLine($"已读取新版本 {latest.Revision}");
    }
}
catch (OrbitException error) when (error.StatusCode == HttpStatusCode.NotFound)
{
    Console.WriteLine("找不到 orders.json，请检查命名空间和演示进程状态。");
}
```

在第三个终端运行以下命令，把最后一个参数换成演示程序实际打印的命名空间。

```sh
dotnet run --file OrbitRead.cs -- demo-0123456789ab
```

第一次运行应看到 1 个可用实例，初始配置正文长度为 15。等待期间，在控制台把 `pageSize` 改为 50 并发布。只读程序应报告已读取新版本。随后退出演示，再次使用原命名空间运行只读程序，实例数应变为 0，修改过的配置仍可读取。若没有编辑过配置，演示正常退出后读取它将得到 404。

## SDK 接口

### 服务发现

通过 [orbit.Services](../src/Orbit.Client/Services/ServiceClient.cs) 调用。注册、更新、续约与注销使用同一个 [InstanceKey](../src/Orbit.Client/Services/InstanceKey.cs)，由服务名、IP、端口、命名空间、分组和可用区共同标识。默认命名空间为 `public`，默认分组为 `DEFAULT_GROUP`，默认可用区为 `DEFAULT`。

| 方法 | 行为 |
| --- | --- |
| `RegisterAsync` | 只创建新实例，重复注册返回 409。默认使用临时租约，返回的 `StateTag` 可用于后续条件操作。 |
| `GetAsync`、`UpdateAsync` | 读取单实例，或通过 `InstanceSettings` 局部更新。省略的字段保持不变，空元数据字典清除原值。 |
| `HeartbeatAsync` | 续约一次，返回建议的下一次续约间隔，单位为毫秒。收到 404 时，应根据业务进程状态决定是否重新注册。 |
| `DiscoverAsync` | 默认只返回可用实例。使用 `zones: ["east", "west"]` 限定可用区。传 `availableOnly: false` 还可查看未过期的禁用、零权重或不健康实例。 |
| `ListAsync` | 分页读取分组内的服务名，页码从 1 开始。 |
| `UnregisterAsync` | 注销指定实例，可传 `expectedState` 防止误删已经编辑的记录。 |

[演示注册代码](../examples/DemoClient/DemoRegistration.cs)展示了如何预选节点、保存状态标记并续约。应用负责调度心跳和选择流量目标。持久实例使用 `new InstanceSettings(Ephemeral: false)`，不靠心跳过期，需要显式维护健康状态和注销。临时实例在默认租约下每 5 秒续约，15 秒没有续约会变为不健康，30 秒后过期。实际间隔以服务端响应为准。

### 配置版本

通过 [orbit.Configs](../src/Orbit.Client/Configuration/ConfigClient.cs) 调用。`ConfigKey` 参数按键名、命名空间、分组排列。读取和发布都返回 [ConfigSnapshot](../src/Orbit.Client/Configuration/ConfigSnapshot.cs)，其中包含 `Content`、`Format`、`Revision` 及 Unix 毫秒时间 `ModifiedAt`。

| 方法 | 行为 |
| --- | --- |
| `GetAsync` | 获取当前快照。空正文有效，配置不存在时返回 HTTP 404。 |
| `PutAsync` | 以 `expectedRevision: 0` 创建新键，正数要求当前版本一致，省略则无条件写入。直接使用发布响应中的修订号。 |
| `DeleteAsync` | 传入原修订号做条件删除。遇到 409 时保留其他人的修改，重新读取并决定如何处理。 |
| `HistoryAsync` | 获取可读历史版本。恢复时将所选旧内容及格式作为一次新发布提交，使用当前修订号做检查。 |
| `WatchAsync` | 传入配置键及已知修订号，等待一轮变化。当前键不存在时填 0。超时返回空集合，删除通知的 `Deleted` 为 true、`Revision` 为 0。 |

[配置示例](../examples/DemoClient/DemoConfiguration.cs)在创建时保存服务端分配的修订号，清理时提交同一修订号。退出前重新读取再按最新版本删除会丢失并发保护。

需要连续监听时，每次变化后重新读取正文，成功处理后再推进本地版本。删除时清除本地缓存并将对应游标重置为 0。长轮询默认最长等待 30 秒，应为 HTTP 超时预留额外传输时间。

## 生命周期、认证与故障切换

- 复用 `HttpClient` 和 `OrbitClient`，调用方最终释放 `HttpClient`。关闭自动重定向和额外重试。地址、令牌在构造时确定，轮换后重新构造客户端。
- 示例从环境变量 `ORBIT_URL` 和 `ORBIT_TOKEN` 读取连接设置。启用认证后，令牌填原值，无需添加 Bearer 前缀。只读流程可用 reader，注册和发布需 writer 或 admin。远程连接请使用 HTTPS。
- 节点列表只填写同一服务端集群的受信任 HTTP(S) 根地址。SDK 检查地址格式，由部署方保证集群归属。[双集群示例](../deploy/README.md)的 alpha 使用端口 8848 和 8849，不能加入 beta 的 8850。服务可用区 `Zone` 与服务端集群无关。
- 演示首次注册前调用 `await client.GetAsync("/health")` 预选就绪节点。若首地址无法连接，可选择备用节点。检查通过后仍可能发生故障，写入失败时先核对实际状态。
- `HttpClient.Timeout` 限制每个节点的单次尝试，取消令牌可限制整个调用。调用方取消后停止切换。

| 场景 | 客户端行为 |
| --- | --- |
| GET 和 `POST /api/v1/instances/heartbeat` | 连接、域名解析失败、响应提前结束、超时或 HTTP 502/503/504 时切换节点。每个不同地址至多访问一次，后续请求优先使用最近成功的节点。 |
| 注册、编辑、发布、删除和配置监听 | 每次调用只发送一次。写入结果不明确时，先查询当前状态。监听失败可由应用使用原游标重新发起。 |
| 非成功 HTTP 响应 | 抛出 [OrbitException](../src/Orbit.Client/OrbitException.cs)，保留 `StatusCode` 和可选的 `Detail`。401 表示未认证，403 表示权限不足，409 表示冲突。 |
| 传输失败 | 节点用尽后抛出最后一次异常，网络失败和请求取消可分别捕获 `HttpRequestException` 与 `OperationCanceledException`。 |

## 验证

[传输测试](../tests/Orbit.UnitTests/Client/OrbitClientTests.cs)、[实例测试](../tests/Orbit.UnitTests/Client/ServiceClientTests.cs)和[配置测试](../tests/Orbit.UnitTests/Client/ConfigSnapshotTests.cs)通过模拟 HTTP 处理器运行，无需启动服务。

```sh
dotnet test tests/Orbit.UnitTests -c Release --filter "FullyQualifiedName~Orbit.UnitTests.Client"
```

Linux 或 macOS 下使用 Python 3.10 及以上版本运行[进程测试](../tests/failover.py)，可检查启动时首地址离线、运行中丢失节点、跨节点续约及退出清理。使用默认临时 SQLite 时，请保持 `ORBIT_TEST_PROVIDER` 和 `ORBIT_TEST_CONNECTION_STRING` 未设置。

```sh
dotnet build Orbit.slnx -c Release
python3 -B tests/failover.py
```
