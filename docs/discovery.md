# 服务发现

**简体中文** · [English](discovery.en.md)

[核心概念](concepts.md) · [C# 客户端](client.md) · [其他语言的 SDK](sdks.md) · [HTTP API](api.md#注册与发现)

这一页说明实例从注册到移除的全过程，以及发布、扩容和故障时怎样控制流量。命令使用 Bash 和 curl，可以在[本机启动的 Orbit](quickstart.md#启动-orbit)上依次执行。

```bash
api=http://127.0.0.1:8848/api/v1
auth="admin:$(cat src/Orbit/data/admin-password)"
json='Content-Type: application/json'
```

## 注册实例

业务应用建议使用 SDK，它会自动续约、断线重连，并在退出时注销。ASP.NET Core 应用只需要一行：

```csharp
builder.AddOrbit().AddRegistration("orders", port: 8080);
```

不能接入 SDK 的目标，例如第三方接口，用控制台或 HTTP 登记为持久实例：

```bash
curl -fsS -u "$auth" "$api/instances" -H "$json" \
  -d '{"service":"guide-orders","ip":"10.0.0.1","port":8080,"zone":"east","ephemeral":false}'
curl -fsS -u "$auth" "$api/instances" -H "$json" \
  -d '{"service":"guide-orders","ip":"10.0.0.2","port":8080,"zone":"west","ephemeral":false}'
```

| | 临时实例 | 持久实例 |
| --- | --- | --- |
| 由谁维护 | 应用通过 SDK 自动续约 | 人工、脚本或部署平台 |
| 目标停止后 | 停止续约 30 秒后移除 | 一直保留，直到手动删除 |
| 健康状态 | 由续约决定，15 秒没有续约变为不健康 | 手动设置，或配置[主动探活](operations.md#持久实例探活) |
| 适合 | 业务应用 | 数据库、第三方接口、不能修改的旧系统 |

## 实例的状态变化

```mermaid
stateDiagram-v2
  [*] --> 健康: 注册
  健康 --> 健康: 续约，默认每 5 秒
  健康 --> 不健康: 15 秒没有续约
  不健康 --> 健康: 重新续约
  不健康 --> 移除: 30 秒没有续约
  健康 --> 移除: 正常退出时注销
  移除 --> [*]
```

以上是临时实例的默认时间，用 `Orbit__UnhealthyAfterMs` 和 `Orbit__ExpireAfterMs` [统一调整](settings.md#两种租约)。改短能更快发现故障，但短暂的网络抖动也更容易误判。

数据库中断时，节点[用内存继续登记和查询实例](operations.md#数据库中断时继续工作)。节点也无法使用内存时，应用不能续约，这段时间不计入租约，恢复后服务列表不会突然变空。

## 查询和订阅

调用方通常只需要能接收流量的实例，加上 `availableOnly=true`：

```bash
curl -fsS -u "$auth" "$api/services/instances?service=guide-orders&availableOnly=true"
curl -fsS -u "$auth" "$api/services/instances?service=guide-orders&zones=east&availableOnly=true"
```

它返回同时满足以下条件的实例：**已启用**、**健康**、**权重大于 0**。不加这个参数时，还会返回停用和不健康的实例，便于管理和排查。

SDK 用[订阅](streams.md)代替反复查询，实例变化后立即收到更新。断线期间沿用最后一次收到的列表，恢复后自动同步。

## 控制流量

实例的权重和启用状态都能在控制台或通过 API 修改，应用会照常续约。

| 操作 | 效果 | 适合 |
| --- | --- | --- |
| 调整 `weight` | 改变流量比例。权重 1 和 9 的两个实例大约接收 10% 和 90% | 新机器预热、配置不同的机器 |
| `weight` 设为 0 | 不再接收新请求，实例仍显示为已启用 | 暂时摘除流量 |
| `enabled` 设为 false | 不再接收新请求，控制台显示已停用 | 维护、排查故障 |

```bash
curl -fsS -u "$auth" -X PATCH "$api/instances" -H "$json" \
  -d '{"service":"guide-orders","ip":"10.0.0.1","port":8080,"zone":"east","weight":9}'
curl -fsS -u "$auth" -X PATCH "$api/instances" -H "$json" \
  -d '{"service":"guide-orders","ip":"10.0.0.2","port":8080,"zone":"west","enabled":false}'
curl -fsS -u "$auth" "$api/services/instances?service=guide-orders&availableOnly=true"
```

最后一条只返回 `10.0.0.1`。权重由 SDK 和[网关](gateways.md)在选择实例时使用，直接调用 HTTP 接口的程序需要自己按权重选择。

### 不中断请求的发布步骤

1. 停用要更新的实例。订阅者很快收到变化，不再向它发送新请求。
2. 等待正在处理的请求结束，通常等于业务的最长请求时间。
3. 停止旧进程，启动新版本。应用正常退出时会注销，启动后重新注册，新注册的实例默认已启用。
4. 在控制台确认新实例健康，再更新下一台。

只有一个实例时，先启动新实例，再停止旧实例。

## 按可用区调用

注册时填写 `zone`，查询时用 `zones` 选择一个或多个可用区，多个值用逗号分隔。例如优先调用同机房的实例，没有可用实例时再查询全部：

```bash
curl -fsS -u "$auth" "$api/services/instances?service=guide-orders&zones=west&availableOnly=true"
curl -fsS -u "$auth" "$api/services/instances?service=guide-orders&availableOnly=true"
```

上一节停用了 `west` 的实例，所以第一条返回空列表，第二条返回 `east` 的实例。Orbit 不会自动跨区切换，是否切换由调用方决定。

## 防止少数实例被压垮

一次网络故障可能让大部分实例同时变得不健康，剩下的少数实例会接收全部流量。为核心服务设置[保护阈值](api.md#保护阈值)，健康比例低于它时，查询会同时返回不健康的实例。

```bash
curl -fsS -u "$auth" -X PUT "$api/services/settings" -H "$json" \
  -d '{"service":"guide-orders","protectThreshold":0.5,"description":"订单服务"}'
curl -fsS -u "$auth" "$api/services/settings?service=guide-orders"
```

默认值是 0，不保护。可以从 0.5 开始，并确认调用方在请求失败时会换一个实例重试。启用前提是不健康的实例多半仍能工作，如果实例经常真的不可用，不要设置得太高。

## 批量管理

扩容或维护时，可以在一次请求中处理最多 100 个实例，要么全部生效，要么全部不生效。控制台的服务详情页也支持勾选多个实例后批量操作。

```bash
curl -fsS -u "$auth" "$api/instances/batch" -H "$json" -d '{"action":"update","items":[
  {"service":"guide-orders","ip":"10.0.0.1","port":8080,"zone":"east","weight":1},
  {"service":"guide-orders","ip":"10.0.0.2","port":8080,"zone":"west","enabled":true}]}'
```

## 清理示例

```bash
curl -fsS -u "$auth" "$api/instances/batch" -H "$json" -d '{"action":"remove","items":[
  {"service":"guide-orders","ip":"10.0.0.1","port":8080,"zone":"east"},
  {"service":"guide-orders","ip":"10.0.0.2","port":8080,"zone":"west"}]}'
curl -fsS -u "$auth" -X DELETE "$api/services/settings?service=guide-orders"
```

## 找不到实例时

依次核对命名空间、分组、可用区和账号权限，再对比带和不带 `availableOnly` 的结果。只有不带时才返回，说明实例已停用、不健康或权重为 0。更多情况见[故障排查](troubleshooting.md#服务发现)。
