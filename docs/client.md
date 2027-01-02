# 用 .NET 10 接入 Orbit

**简体中文** · [English](client.en.md)

[返回首页](../README.md) · [HTTP 契约](api.md) · [部署示例](../deploy/README.md) · [客户端源码](../src/Orbit.Client)

[OrbitHub.Client](../src/Orbit.Client/OrbitClient.cs) 仅依赖 .NET 10 自带的 HTTP、JSON 和文件接口。它负责续约和订阅，应用负责选择流量目标、处理断网策略和管理凭据。

ASP.NET Core 和 Worker 应用推荐从 [OrbitHub.Extensions](hosting.md) 开始，它把配置接入 `IConfiguration`，并随宿主管理注册。网关项目可直接选用 [OrbitHub.Yarp 或 OrbitHub.Ocelot](gateways.md)。两个适配包都会引入 OrbitHub.Client，在后台订阅可用实例。

## 安装

业务应用只需引用 `OrbitHub.Client`，服务端单独部署。在自己的 .NET 10 应用目录中执行以下命令。

```bash
dotnet add package OrbitHub.Client --version 0.0.2
```

包名以 `OrbitHub` 开头，代码中仍引用 `Orbit`，例如 `using Orbit.Client;`。同一解决方案内也可直接添加项目引用，见 [DemoClient](../examples/DemoClient/DemoClient.csproj)。两种引用方式选一种即可。

### 使用本地包

要试用还没有发布的改动时，可以从源码生成包，以下步骤适用于全部四个包。先提高 [Directory.Build.props](../Directory.Build.props) 中的 `OrbitPackageVersion`，避免与 nuget.org 上的同版本混淆，再在仓库根目录打包。

```bash
dotnet restore Orbit.slnx --locked-mode
dotnet pack Orbit.slnx -c Release --no-restore -o ./artifacts/packages
```

再把输出目录加入 NuGet 源，只需添加一次。请保留 nuget.org 源，用来还原第三方依赖。

```bash
dotnet nuget add source /absolute/path/to/Orbit/artifacts/packages --name orbit-local
```

之后执行 `dotnet add package` 时指定新的版本号。NuGet 按版本号缓存包，每次修改后都要提高版本号再打包。

## 跑通一次注册与发现

从仓库根目录打开两个终端。第一个启动默认单机服务，第二个启动[示例](../examples/DemoClient/Program.cs)。

```sh
dotnet restore Orbit.slnx --locked-mode
dotnet run --project src/Orbit
```

```sh
export ORBIT_CLUSTER_ID=default ORBIT_USERNAME=admin
export ORBIT_PASSWORD="$(cat src/Orbit/data/admin-password)"
dotnet run --project examples/DemoClient -- --managed
```

记下第一行的 `demo-...` 命名空间。看到“在线列表 1 个实例”后，在[控制台](http://127.0.0.1:8848)切换到该空间，开启顶部的自动刷新，查看 `demo-orders` 的最近心跳。它应持续更新，终端只在列表变化时再打印。示例注册了 `127.0.0.1:18080`，没有在该地址启动业务服务。

停掉服务端，示例会提示连接中断。保持数据目录不变，超过默认的 30 秒过期时间后重启服务端。示例会重新注册并恢复订阅。按 Ctrl+C 退出示例，刷新控制台确认实例消失。

| 启动参数 | 可以观察到的行为 |
| --- | --- |
| `--managed` | SDK 托管续约和恢复，同时打开 SSE 连接订阅实例列表，使用应用编码 `demo-orders`。 |
| `--watch` | 示例自己调用心跳，发布 `orders.json`，打印“心跳成功，发现 1 个健康实例”。退出时仅清理本次创建且未被修改的版本。 |
| 不传参数 | 手工模式执行一轮后清理退出，适合本地冒烟测试。 |

上面使用自动生成的管理员密码。改用其他账号时，把 `ORBIT_USERNAME` 和 `ORBIT_PASSWORD` 换成它的用户名和密码。示例会生成随机空间，需要有对应写权限。强制审批模式下请使用 `--managed`，手工模式中的直接发布会被拒绝。[双集群示例](../deploy/README.md)使用 `ORBIT_CLUSTER_ID=alpha` 和 `ORBIT_URL=http://127.0.0.1:8848,http://127.0.0.1:8849`。

## 在应用里建立连接

从仓库根目录为现有的 .NET 10 项目添加引用，把路径换成自己的项目。

```sh
dotnet add ./MyApp/MyApp.csproj reference ./src/Orbit.Client/Orbit.Client.csproj
```

后面的片段共用下面的 `http`、`orbit` 和 `ct`。应用启动时构造一次，先结束订阅和租约，再释放连接池。

```csharp
using System.Net;
using Orbit.Client;
using Orbit.Client.Configuration;
using Orbit.Client.Services;
using Orbit.Client.Snapshots;

var urls = Environment.GetEnvironmentVariable("ORBIT_URL") ?? "http://127.0.0.1:8848";
var nodes = urls.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
    .Select(url => new Uri(url, UriKind.Absolute)).ToArray();
var username = Environment.GetEnvironmentVariable("ORBIT_USERNAME");
var password = Environment.GetEnvironmentVariable("ORBIT_PASSWORD");
var cluster = Environment.GetEnvironmentVariable("ORBIT_CLUSTER_ID") ?? "default";
using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
{
    Timeout = TimeSpan.FromSeconds(4)
};
var orbit = new OrbitClient(http, nodes, username, password, expectedClusterId: cluster,
    clientId: Environment.GetEnvironmentVariable("ORBIT_CLIENT_ID"),
    appId: Environment.GetEnvironmentVariable("ORBIT_APP_ID"));
using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
var ct = stop.Token;
```

- 只填写可信的 HTTP(S) 根地址。生产环境使用 HTTPS，禁用自动重定向和外层写重试。身份探测本身会携带账号和密码，不能把陌生地址加入列表。
- 提供 `expectedClusterId` 后，每次发送业务请求前先读取该节点的 `GET /api/v1/identity`，跳过集群不匹配的地址。所有节点都不匹配会抛出 `InvalidDataException`。省略该参数时直接信任地址列表。代理后端也要指向同一集群。
- `appId` 填[应用中心](applications.md)里的应用编码，便于管理员从订阅目录定位应用。它不参与授权。
- `clientId` 是灰度分流使用的稳定标识，建议每个部署单元分配一个。它与注册实例的端口、可用区和接入账号相互独立。更换密码后重新构造客户端。
- `labels` 用于[按标签灰度](releases.md#指定-ip-或标签)，例如 `new Dictionary<string, string> { ["region"] = "hz" }`。读取和监听会自动带上。
- `HttpClient.Timeout` 限制一次 HTTP 往返。可用链接的取消令牌为整次操作设置预算。多节点和身份探测可能产生多次往返，超时应结合心跳频率调整。

## 生产者托管租约

在业务端口开始接收请求后再进入以下代码。生产进程应监控 `Completion`，续约永久失败时将自身标为未就绪并记录错误。

```csharp
var key = new InstanceKey("orders", "127.0.0.1", 18080, Zone: "east");
await using var lease = await orbit.Services.MaintainAsync(key, ct: ct);
Console.WriteLine($"已注册 {lease.Current.Service}");
await lease.Completion;
```

[托管会话](../src/Orbit.Client/Services/ServiceRegistration.cs)首次只创建一次，冲突返回 409。随后按服务器建议的间隔续约。网络暂时不可用，或收到 408、429、499 和 5xx 时，使用带随机抖动的指数退避，最多等待 5 秒。服务端返回这类状态后，下一轮改用其他节点。恢复后先发条件心跳，只有收到租约不存在的 404 才重建。服务端拒绝认证、状态冲突或协议错误会通过 `Completion` 和异步释放报告。

**崩溃后快速重启**　进程异常退出后，旧租约最多保留服务端的 `ExpireAfterMs`，默认 30 秒。在此期间用相同地址注册会收到 409。固定 IP 和端口的部署可以指定等待上限：

```csharp
await using var lease = await orbit.Services.MaintainAsync(key, settings: null,
    takeoverTimeout: TimeSpan.FromSeconds(45), ct);
```

SDK 约每秒只读查询一次，确认旧实例过期或注销后才重新注册，不会覆盖仍在续约的进程。超过上限仍被占用时抛出原始 409，持久实例不会过期，立即抛出。上限应大于 `ExpireAfterMs`，等待期间本实例尚未进入服务列表。

**崩溃后立即移除**　设置 `RemoveOnDisconnect` 后，SDK 多保持一条代表实例的连接，进程崩溃后注册中心在几秒内移除实例。从 0.0.7 起可用，需要 OrbitHub.Client 0.0.3 或更高版本。规则和限制见[进程崩溃后立即移除](discovery.md#进程崩溃后立即移除)。

```csharp
await using var lease = await orbit.Services.MaintainAsync(key, new() { RemoveOnDisconnect = true }, ct);
```

`IsConnected` 表示这条连接是否正常，`ConnectionError` 是最近一次失败的原因。连接失败不影响续约，实例照常按租约过期。

**运维调权与注销**　Orbit 在临时实例的元数据中使用服务端分配的 `orbit.registration` 标识本次注册。标识公开可见，不提供授权能力。应用不要自行传入此键。

- 调权、停用或替换业务元数据会改变状态标记。遇到 409 时，新 SDK 重新查询该实例。只有实例键、临时类型和原注册标识都匹配，才会用最新的 `stateTag` 续约。管理员的改动在当前租约有效期内保留。过期后重新注册使用最初传给 SDK 的设置。
- 删除后在相同地址重新注册会更换标识。旧会话不能续约或清理新注册。旧服务器只回显请求值，SDK 无法确认注册归属时仍停止续约。
- 取消令牌停止后台任务，`await using` 离开作用域时执行条件注销，最多等待 5 秒。进程异常退出后，由服务端按租约回收。

建议先[统一升级服务端](upgrade.md)，再更新 SDK 并重新建立托管会话。

若应用已有调度器，使用 [RegisterAsync、HeartbeatAsync 和 UnregisterAsync](../examples/DemoClient/DemoRegistration.cs) 手工管理。持久实例通过 `new InstanceSettings(Ephemeral: false)` 创建，需要显式更新健康状态和注销。

## 消费者订阅实例

```csharp
try
{
    await foreach (var result in orbit.Services.StreamAsync("orders", zones: ["east"], ct: ct))
    {
        if (result.IsStale)
        {
            Console.WriteLine("发现服务暂时不可用，暂停分配新流量。");
            continue;
        }
        Console.WriteLine($"当前可用实例数 {result.Value.Count}");
        // 在这里原子替换应用的路由表。空列表意味着当前没有可用实例。
    }
}
catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
```

`StreamAsync` 建立 [SSE 长连接](streams.md)并返回当前快照，之后报告增删、设置、健康状态或在线状态变化。普通心跳不会产生重复通知。无法转发 SSE 的环境仍可以用 `SubscribeAsync` 轮询，默认间隔 2 秒，最小间隔 100 毫秒。轮询每次都是单独的查询，无法显示在长连接目录。两种方式遇到网络故障、408、429、499 和 5xx 时都会换节点重试，期间交付一次 `IsStale=true` 的结果。权限错误仍会抛出异常并结束。

默认只返回健康、启用且权重大于零的实例。服务的[保护阈值](api.md#保护阈值)生效时，也会返回不健康的实例。`availableOnly: false` 可查看所有未过期实例。推送断线时会返回 `IsStale=true` 的空列表，采集时间为 `DateTimeOffset.MinValue`。恢复连接后回到实时列表。单次严格读取用 `DiscoverAsync`，允许降级时用 `ReadAsync`。

### 按模式订阅

要同时跟踪一批服务，并自动发现以后新增的服务，使用 `StreamPatternAsync`。`*` 匹配任意长度的字符。

```csharp
await foreach (var result in orbit.Services.StreamPatternAsync("order-*", ct: ct))
{
    if (result.IsStale) continue;
    foreach (var (service, instances) in result.Value)
        Console.WriteLine($"{service} 有 {instances.Count} 个可用实例");
}
```

每次返回全部匹配的服务，键为服务名。没有变化的服务沿用原来的列表对象，可以用引用比较找出变化的服务。断线时返回一次 `IsStale=true` 的空字典。

配置用 `orbit.Configs.StreamPatternAsync`，每次返回一批变化。第一批列出全部已有的配置，之后新建、修改和删除各通知一次。

```csharp
await foreach (var changes in orbit.Configs.StreamPatternAsync("app-*.json", ct: ct))
    foreach (var change in changes)
        Console.WriteLine(change.Deleted ? $"{change.Key} 已删除" : $"{change.Key} 的修订号为 {change.Revision}");
```

两者都只返回账号能读取的内容，不使用离线快照，需要 OrbitHub.Client 0.0.2 和服务端 0.0.6，或更高版本。事件格式和权限见[按模式订阅一批服务或配置](streams.md#按模式订阅一批服务或配置)。

### 批量管理实例和服务设置

管理工具可以一次处理同一空间的最多 100 个实例，任何一个失败时全部不生效。需要持续在线的应用仍应使用上面的托管租约。

```csharp
var first = new InstanceKey("orders", "10.0.0.1", 8080);
var second = new InstanceKey("orders", "10.0.0.2", 8080);
await orbit.Services.RegisterAllAsync(
    [new(first, new() { Ephemeral = false }), new(second, new() { Ephemeral = false })], ct);
await orbit.Services.UpdateAllAsync([new(first, new() { Weight = 5 }), new(second, new() { Enabled = false })], ct);
await orbit.Services.SaveSettingsAsync(new("orders", ProtectThreshold: 0.6, Description: "订单服务"), ct);
await orbit.Services.UnregisterAllAsync([new(first), new(second)], ct);
```

应用重启后会用自己的设置重新注册，`UpdateAllAsync` 的修改随之失效。需要长期保留时，改用[运维设置](api.md#运维设置)，它一直有效，直到撤销：

```csharp
var host = new InstanceKey("orders", "10.0.0.1", 8080);
await orbit.Services.OverrideAllAsync([new(host, new() { Weight = 0 })], ct);
foreach (var item in await orbit.Services.ListOverridesAsync(service: "orders", ct: ct))
    Console.WriteLine($"{item.Ip}:{item.Port} 权重 {item.Weight}，应用自己的权重 {item.Own?.Weight}");
await orbit.Services.RestoreAllAsync([new(host)], ct);
```

### 按权重选择一个实例

```csharp
using var selector = new ServiceSelector(orbit, new OrbitServiceTarget("orders", zones: ["east"]));
var endpoint = await selector.SelectAsync(ct);
Console.WriteLine($"连接 {endpoint.Address}");
```

[ServiceSelector](../src/Orbit.Client/Services/ServiceSelector.cs) 在首次选择时建立一条订阅，之后只读内存，可由所有请求共用。连接失败时调用 `ReportFailure(endpoint)`，默认 10 秒内优先选择其他实例。与上面的 `StreamAsync` 不同，断线时它沿用最后收到的列表，撤销读取权限时才清空。没有可用实例时抛出 `HttpRequestException`。

使用 `HttpClient` 的应用无需自行选择，见[按服务名调用其他服务](hosting.md)。

### 推空保护

网络隔离或误操作可能使一个服务的全部实例同时从注册中心消失，而应用仍在正常运行。开启推空保护后，订阅的列表突然变空时继续使用最后一份，出现新的实例后立即更新。

```csharp
var orbit = new OrbitClient(http, endpoints, username, password) { EmptyProtection = true };
```

- 对 `StreamAsync`、`SubscribeAsync`、`StreamPatternAsync`、`ServiceSelector`、`HttpClient` 集成和两个网关适配包都有效。按模式订阅时每个服务单独保护。
- 保留旧列表时，订阅结果的 `IsProtected` 为 `true`。网关写入一条警告日志。
- `DiscoverAsync` 仍然返回注册中心的真实结果。账号失去读取权限时照常清空列表。
- 客户端无法区分故障和有意下线。**整个服务确实下线后，正在运行的调用方仍会访问旧地址，直到重启。** 因此默认关闭。

需要 OrbitHub.Client 0.0.3 或更高版本。使用 `AddOrbit` 时在配置中写 `"OrbitClient": { "EmptyProtection": true }`。

### 手动指定地址和配置

Orbit 完全不可用时，可以用[本地应急文件](override.md)让正在运行的应用改用指定的地址和配置。

```csharp
using Orbit.Client.Overrides;

var file = new OverrideFile("/etc/orders/orbit-override.json")
{
    Changed = state => logger.LogWarning(state.Error, "本地应急文件的状态：{State}", state)
};
var orbit = new OrbitClient(http, endpoints, username, password) { Overrides = file };
```

使用 `AddOrbit` 时只要设置 `OrbitClient:OverrideFile`，日志自动写入。

## 配置读取、灰度和版本保护

先以手工模式运行演示，把下列空间替换成实际输出。示例使用 2 秒长轮询，为 4 秒 HTTP 超时留出余量。

```csharp
var config = new ConfigKey("orders.json", "demo-0123456789ab");
try
{
    var current = await orbit.Configs.GetAsync(config, ct);
    Console.WriteLine($"已读取修订号 {current.Revision}");
    var updates = await orbit.Configs.WatchAsync([new(config, current.Revision)], 2000, ct);
    if (updates.Count != 0 && !updates[0].Deleted)
    {
        var next = await orbit.Configs.GetAsync(config, ct);
        Console.WriteLine($"新修订号 {next.Revision}");
    }
    else if (updates.Count != 0) Console.WriteLine("配置已删除。");
}
catch (OrbitException ex) when (ex.Code == OrbitErrorCodes.ConfigNotFound)
{
    Console.WriteLine("配置不存在，请核对空间或等待创建。");
}
```

- `GetAsync` 和 `WatchAsync` 自动使用同一个 `clientId`。省略时读取正式版。灰度转正式或撤销时修订号可能减小，只比较相等性。监听超时返回空集合，删除时对应游标重置为 0。应用成功切换配置后再推进游标。
- 直接发布允许时，使用 `PutAsync(key, content, "json", expectedRevision: 0)` 仅创建。更新或删除时传入正式版修订号。冲突后重新读取并比较，避免覆盖别人的修改。历史通过 `HistoryAsync` 获取。审批、导入导出入口见 [HTTP 文档](api.md)。
- GET 和心跳遇到连接、DNS、传输中断、超时或 502、503、504 时切换节点。每个不同地址单轮只尝试一次，后续优先上次成功的节点。节点[用内存副本响应](operations.md#数据库中断时继续工作)时，先询问其他节点，都只有副本时返回最新的一份，并在 `CapturedAt` 中给出副本的时间。写入和单次监听发送后不自动重放。遇到不确定的写入结果先查询实际状态。
- 非成功响应抛出 [OrbitException](../src/Orbit.Client/OrbitException.cs)。按 `Code` 判断具体原因，例如 `OrbitErrorCodes.ConfigChanged`，取值见[错误码](errors.md)。旧版服务端和代理返回的错误没有 `Code`，此时按 `StatusCode` 处理。异常消息只含状态码和错误码，可以写入日志。避免记录密码、正文或 `Detail`。

读取配置和查询服务可以由[节点内存](architecture.md#节点内存中的读取)响应，内容最多是 1 秒前的。同一个 `OrbitClient` 写入后，以及收到通知后，立即读取一定得到新内容。其他应用刚发布的内容，在没有收到通知时可能晚 1 秒才能读到。

## 查找、批量删除配置和填写说明

下面查找正文中含有旧数据库地址的配置，逐条打印位置，再把确认不用的一批删除。删除时带上查到的修订号，期间有人改过其中任何一条，就会返回 409，全部保留。

```csharp
var found = await client.Configs.SearchAsync(new("dev", Content: "db-old.internal"), ct);
foreach (var item in found.Items)
    Console.WriteLine($"{item.Group}/{item.Key} 第 {item.Match?.Line} 行");

var unused = found.Items.Where(item => item.Key.StartsWith("legacy-"))
    .Select(item => new ConfigCursor(new(item.Key, item.NamespaceId, item.Group), item.Revision)).ToArray();
if (unused.Length > 0) await client.Configs.DeleteAllAsync(unused, ct);

await client.Configs.DescribeAsync(new("orders.json", "dev", "shop"), "订单服务的超时和重试，负责人小李", ct);
```

一次最多删除 100 条，须属于同一个命名空间。查找规则见[按正文查找](api.md#按正文查找)。

## 克隆配置、管理容量与查询在线订阅

以下示例使用管理员身份，假设 `dev` 空间中已有 `shop/orders.json`。克隆按稳定版修订号执行，读取来源时请使用未设置 `clientId` 的客户端，避免读到灰度版本。普通账号拥有来源读取和目标写入权限也能克隆。

```csharp
var management = new OrbitClient(http, nodes, username, password, expectedClusterId: cluster);
var sourceKey = new ConfigKey("orders.json", "dev", "shop");
var targetKey = sourceKey with { NamespaceId = "staging" };
var sourceVersion = await management.Configs.GetAsync(sourceKey, ct);
var copy = await management.Configs.CloneAsync(sourceKey, sourceVersion.Revision, targetKey, ct: ct);
Console.WriteLine(copy.ApprovalId > 0
    ? $"待审批，申请号 {copy.ApprovalId}"
    : $"已发布，目标修订号 {copy.Revision}");

var usage = await management.Configs.GetQuotaAsync("staging", ct);
Console.WriteLine($"当前 {usage.UsedKeys} 个配置，正文占 {usage.UsedBytes} 字节");
var connections = await management.Subscriptions.ListAsync("staging",
    kind: "config", group: "shop", name: "orders.json", appId: "shop-web", ct: ct);
Console.WriteLine($"匹配的在线监听共 {connections.Total} 条");
// 0.0.7 起可以看到各客户端收到的修订号，behind 表示还没有收到最新内容。
foreach (var item in connections.Versions ?? [])
    Console.WriteLine($"修订 {item.Revision} · {item.Clients} 个客户端 · {item.State}");
```

- `CloneAsync` 默认仅新建。覆盖已有配置须传 `expectedRevision`，值为目标当前修订号。来源已变化、目标冲突或容量不足时，重新读取再处理 HTTP 409。
- 调整配额需管理员权限。例如 `await management.Configs.SetQuotaAsync("staging", 100, 1_048_576, ct)` 同时限制 100 个键和 1 MiB UTF-8 正文。某项上限设为零表示取消该项限制。
- [订阅目录](streams.md)仅管理员可查。服务订阅用 `kind: "service"`，省略筛选项表示不限。默认页码为 1、每页 50 条，`pageSize` 上限为 500。调用方自己的 `appId` 不会自动成为筛选条件。

## 可选的离线快照

默认不落盘。只在应用能接受旧数据时启用，并由部署环境提供固定的 32 字节随机密钥，以下示例从 Base64 环境变量读取。不要把密钥和快照放在同一个目录。

```csharp
var secret = Convert.FromBase64String(Environment.GetEnvironmentVariable("ORBIT_SNAPSHOT_KEY")
    ?? throw new InvalidOperationException("未配置快照密钥"));
var policy = new SnapshotOptions("./private/orbit", secret, TimeSpan.FromSeconds(30));
var offline = new OrbitClient(http, nodes, username, password, expectedClusterId: cluster, snapshots: policy);
var hosts = await offline.Services.ReadAsync("orders", ct: ct);
Console.WriteLine($"离线数据 {hosts.IsStale}，采集于 {hosts.CapturedAt:O}");
```

`Services.ReadAsync`、`Services.SubscribeAsync` 和 `Configs.ReadAsync` 会先请求远端。成功后使用 AES-GCM 加密并原子替换快照。快照按集群、密码和查询条件隔离，包括配置的灰度标识。应用重启后可以复用相同目录与密钥。

`Configs.StreamAsync` 和 `WatchAsync` 报告的修订号与本地快照相同时，快照保留。版本已更新或配置已删除时，快照立即作废，下次 `ReadAsync` 成功后重新生成。有效期从最近一次成功读取算起，通知不会延长。配置长期不变时，按应用能接受的最长时间设置有效期，或定期调用 `ReadAsync`。

目录应限制为应用账号独占，Unix 新建文件权限为 0600。初始化快照时目录必须可创建。运行期间写入或清理失败，当前客户端停用缓存降级，已完成的实时请求仍返回成功。目录恢复后先清理旧快照，再重建客户端。

只有临时网络故障允许读取旧值，必须检查 `IsStale` 和 `CapturedAt`。到达有效期、时钟倒退到采集时间之前、文件损坏或密钥变化时均拒绝使用，单次读取会抛出原网络异常。401、403、404 不触发降级，并使该查询的本地副本失效。断网时无法获知新发生的权限撤销或配置删除，对此敏感的数据请使用严格在线读取。过期和轮换后不再使用的文件需按应用数据保留策略清理。

## 验收

以下命令从仓库根目录执行。[单元测试](../tests/Orbit.UnitTests/Client)无需服务端。两个进程测试在 Linux 或 macOS 上使用 Python 3.10+，默认创建临时 SQLite 库。

```sh
dotnet build Orbit.slnx -c Release
dotnet test tests/Orbit.UnitTests -c Release --no-build --filter "FullyQualifiedName~Orbit.UnitTests.Client"
python3 -B tests/failover.py
python3 -B tests/sdk.py
```

[故障切换测试](../tests/failover.py)检查冷启动和运行时切换。[托管测试](../tests/sdk.py)混入错误集群地址，暂停目标服务超过租约期限，验证恢复注册、再次续约及退出清理。
