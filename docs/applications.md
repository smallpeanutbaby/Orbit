# 应用中心

**简体中文** · [English](applications.en.md)

[返回首页](../README.md) · [控制台](console.md) · [接入 .NET](client.md) · [账号与权限](identity.md) · [OpenAPI](openapi.yaml)

值班时接到“下单失败”的报告，进入 **应用中心**，搜索应用编码、服务名或配置键。点开应用卡片后，先确认负责人、团队和业务版本，再检查实例、配置和近期发布。依赖图上的应用可以直接打开。

![应用中心按名称与团队筛选应用](images/applications.png)

## 建立订单和库存两条应用记录

在控制台顶部选择同一个集群和命名空间。首次启动时目录为空。管理员可以在应用部署前录入资源声明。

1. 打开 **应用中心 → 新建应用**，创建编码为 `inventory` 的库存中心。填写负责人并保存。
2. 再创建 `orders`，录入订单中心负责人、团队和业务版本。勾选依赖的库存中心。
3. 从已有资源中选择服务与配置，或手动录入 `DEFAULT_GROUP` 下的服务 `order-api` 和配置 `order.json`。还可以选择已有的服务账号。
4. 保存后，订单详情页的下游有库存中心。点击库存中心，订单中心会出现在上游。若双方相互调用，图上分别列出两个方向。
5. 到 **服务发现** 注册 `order-api` 的实例，到 **配置中心** 发布 `order.json`。回到订单详情页，即可看到运行地址和正式修订号。撤销实例不会删除应用声明。

| 查看位置 | 数据含义 |
| --- | --- |
| 依赖拓扑 | 箭头从使用方指向被依赖方。按人工声明绘制，只显示当前节点的直接关系，不推断调用次数或延迟 |
| 服务与实例 | 当前集群和空间内按分组、服务名精确匹配的端点。保留停用、不健康的实例，过滤租约已过期的实例 |
| 关联配置 | 生效的稳定版元数据。未发布或已删除时保留配置声明，查看正文需另有权限 |
| 近期发布 | 先按可读取的关联键过滤，再按申请编号倒序列出最近 50 条。直接发布的修订可在配置历史中查看 |
| 服务账号 | 管理员可查看关联账号的启用状态和是否持有凭据。轮换、停用和授权操作在 **账号与授权** 完成 |
| 订阅与监听 | 管理员按客户端上报的 `appId` 查询正在订阅的资源。未上报编码的连接不会出现在这个筛选结果中 |

## 用 HTTP 复现

按[快速入门](quickstart.md)启动本机默认节点。以下命令在独立的 `shop-demo` 空间创建数据。请在仓库根目录执行，命令使用自动生成的管理员密码。

```bash
api=http://127.0.0.1:8848/api/v1
auth="admin:$(cat src/Orbit/data/admin-password)"
curl -fsS -u "$auth" -X PUT "$api/applications" -H 'Content-Type: application/json' \
  -d '{"namespaceId":"shop-demo","code":"inventory","name":"库存中心","owner":"小林"}'
curl -fsS -u "$auth" -X PUT "$api/applications" -H 'Content-Type: application/json' \
  -d '{"namespaceId":"shop-demo","code":"orders","name":"订单中心","owner":"李敏","team":"交易","version":"1.2.0","dependsOn":["inventory"],"services":[{"group":"DEFAULT_GROUP","service":"order-api"}],"configs":[{"group":"DEFAULT_GROUP","key":"order.json"}]}'
curl -fsS -u "$auth" "$api/applications?namespaceId=shop-demo"
curl -fsS -u "$auth" "$api/applications/orders?namespaceId=shop-demo"
```

列表返回的 `edges` 应包含 `{"source":"orders","target":"inventory"}`。详情里 `application.services` 存放声明，`instances` 展示实际运行实例。刚创建的空间还没有注册实例时，后者为空。

| 请求 | 需要的条件 |
| --- | --- |
| `GET /api/v1/applications` | 可通过 `namespaceId` 选空间，省略时为 `public` |
| `GET /api/v1/applications/{code}` | 与列表使用相同的空间和资源权限 |
| `PUT /api/v1/applications` | 管理员提交完整资料。创建时省略 `expectedState`，更新时填写上次读取到的 `stateTag`。只读字段 `stateTag`、`updatedAt` 不放进请求体 |
| `DELETE /api/v1/applications/{code}` | 管理员在查询参数中提供 `namespaceId` 和 `expectedState`。先删除或解除引用它的上游关系 |

每次更新都会替换整份资料。未提供的可选数组按空列表保存。若收到 409，请重新读取并核对差异，同时检查依赖是否存在、是否其他应用已经认领该服务。清理演示数据时，按 `orders`、`inventory` 的顺序在控制台删除。关联的服务、配置和账号都会保留。

## 在 C# 项目中维护应用

引用 [OrbitHub.Client](../src/Orbit.Client) 后，将下列示例放入 .NET 10 控制台程序。先执行上方两个 HTTP 写入命令。这里使用本机默认节点，用环境变量 `ORBIT_USERNAME` 和 `ORBIT_PASSWORD` 提供管理员的用户名和密码。

```csharp
using Orbit.Client;

using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
var client = new OrbitClient(http, [new Uri("http://127.0.0.1:8848")],
    Environment.GetEnvironmentVariable("ORBIT_USERNAME"), Environment.GetEnvironmentVariable("ORBIT_PASSWORD"),
    expectedClusterId: "default", appId: "orders");
var detail = await client.Applications.GetAsync("orders", "shop-demo");
var updated = await client.Applications.SaveAsync(detail.Application with { Version = "1.2.1" });
var graph = await client.Applications.ListAsync("shop-demo");
Console.WriteLine($"{updated.Name} {updated.Version}，共 {graph.Edges.Count} 条依赖");
```

新增应用时传入 `new Orbit.Client.Applications.ApplicationInfo("portal", "商城首页", "小何", "shop-demo")`，保存后使用返回对象里的最新标记。调用 `client.Applications.DeleteAsync(updated)` 会在删除前比对该标记。默认只重试读取，写入超时后先重新查询。

## 关联规则和可见范围

- 集群、命名空间和应用编码共同确定应用身份。编码长度为 1 到 64，首字符为小写英文字母或数字，后续可含点、下划线和连字符。名称、负责人必填，二者与团队、业务版本各最多 120 个字符，说明最多 500 个字符。
- 每个应用的服务、配置、依赖和服务账号列表各最多 64 项，列表内禁止重复。一个空间内同一分组的同名服务只能归属一个应用，配置和账号可复用。依赖必须在同一空间内，不能直接依赖自身。
- 部署角色可以查看全部应用资料。动态账号只能看到至少拥有一条可见资源关联的应用，服务与配置逐项裁剪，隐藏应用及其依赖边不会返回。业务版本、团队、负责人和说明对能查看该应用的用户可见，请勿填写凭据。
- 关联账号不会改写授权。客户端上报的 `appId` 仅供筛选和定位，不能证明调用者身份，也不会自动创建应用。访问控制仍以[账号及资源授权](identity.md)为准。
- 资料变更、服务归属检查和审计在空间锁内一起提交。只要存在应用，删除该命名空间就会被拒绝。查看 `application.create`、`application.update`、`application.delete` 审计可定位操作人和目标编码。
- 列表和拓扑一次加载当前空间内的应用资料。详情按关联批量读取实际资源，配置正文始终单独授权。大型空间请按业务边界划分并用真实部署规模测试。

## 回归验证

```bash
dotnet build Orbit.slnx -c Release
dotnet test tests/Orbit.UnitTests -c Release --no-build --filter 'FullyQualifiedName~Applications|FullyQualifiedName~ApplicationClient'
python3 tests/applications.py
```

[多节点用例](../tests/applications.py)覆盖同一服务的并发认领、旧表单覆盖、停用凭据、受限视图与空间删除保护。[跨库迁移](../tests/portable.py)另行检查应用、实例、配置、发布记录和配额在目标库的一致性。
