# 本地快速入门

**简体中文** · [English](quickstart.en.md)

[项目首页](../README.md) · [控制台](console.md) · [C# 客户端](client.md) · [HTTP API](api.md)

本例在默认命名空间 `public` 注册一个订单服务、监听配置变更，并将两项资源关联到同一个应用。请使用空的本地数据库。

## 启动 Orbit

安装 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) 和 Git。以下命令使用 Bash，在 macOS 或 Linux 上可直接运行。控制台随服务端启动，无需单独构建前端。

```bash
git clone https://github.com/smallpeanutbaby/Orbit.git
cd Orbit
dotnet restore Orbit.slnx --locked-mode
dotnet run --project src/Orbit -c Release --no-restore
```

打开 [本地控制台](http://127.0.0.1:8848)。默认使用 SQLite，数据保存在 `src/Orbit/data/orbit.db`。用户名是 `admin`，密码在首次启动时自动生成，显示在启动日志里，也保存在 `src/Orbit/data/admin-password`。首次启动只接受本机请求。给其他人使用前，先[创建各自的账号](identity.md)。

## 注册与发现

保留服务端终端，另开一个终端进入仓库目录，执行以下命令。每个请求都要提供账号和密码，这里使用管理员账号。示例登记的是一个持久实例，便于在控制台查看。它不会启动真正的订单服务，也无需占用 9080 端口。

```bash
base=http://127.0.0.1:8848
api=$base/api/v1
auth="admin:$(cat src/Orbit/data/admin-password)"
curl -fsS "$base/health"
curl -fsS -u "$auth" -X POST "$api/instances" -H 'Content-Type: application/json' \
  -d '{"service":"orders-demo","ip":"127.0.0.1","port":9080,"zone":"east","ephemeral":false}'
curl -fsS -u "$auth" "$api/services/instances?service=orders-demo&zones=east&availableOnly=true"
```

第一条请求返回 `"status":"UP"`，注册返回 HTTP 201，最后一条的 `items` 有一个地址 `127.0.0.1:9080`。打开 **服务发现 → orders-demo**，禁用该实例并重复最后一条请求，结果变成 `{"items":[],"protected":false}`。重新启用后它会再次出现。

![服务发现中的分组、可用区、实例数和健康状态](images/services.png)

## 发布和监听配置

在刚才的终端发布第一版配置。省略命名空间和分组时，Orbit 使用 `public` 和 `DEFAULT_GROUP`。

```bash
curl -fsS -u "$auth" -X PUT "$api/configs" -H 'Content-Type: application/json' \
  -d '{"key":"orders-demo.yaml","format":"yaml","content":"timeoutMs: 1500","expectedRevision":0}'
curl -fsS -u "$auth" "$api/configs?key=orders-demo.yaml"
```

记下响应中的 `revision`。它是全库递增的修订号，首个版本未必是 1。下方命令会提示你输入该数字，然后等待最多 30 秒。

```bash
read -r -p '输入刚才的 revision 数字，按回车开始监听 ' rev
curl -fsS -u "$auth" -X POST "$api/configs/watch" -H 'Content-Type: application/json' \
  -d "{\"items\":[{\"key\":\"orders-demo.yaml\",\"revision\":$rev}],\"timeoutMs\":30000}"
```

在等待期间打开 **配置中心 → orders-demo.yaml**，把 `1500` 改成 `2500` 并提交。监听返回发生变化的键和新修订号。再次执行上面的 GET 即可读取新正文。若已超时，保留原修订号重新监听即可。

![配置中心按键、分组、格式和版本展示配置，正文按需加载](images/configs.png)

## 关联应用

打开 **应用中心 → 新建应用**，填写编码 `orders-demo`、名称「订单演示」和负责人。在服务和配置区域分别选择或填写 `DEFAULT_GROUP` 下的 `orders-demo`、`orders-demo.yaml`，保存后从应用卡片进入详情。初次使用时，应用目录需要自己建档。仅注册一个实例不会自动创建应用。

[完整示例](applications.md)包含两个相互关联的应用、HTTP 请求和 C# 代码。试用结束可先删除演示应用。删除资料会保留服务和配置，便于单独管理它们。

## 清理演示数据

只删除本次新建的两个演示资源。重复执行注册或首次发布遇到 HTTP 409，先确认已有对象是否属于本次演示。

```bash
curl -fsS -u "$auth" -X DELETE "$api/instances?service=orders-demo&ip=127.0.0.1&port=9080&zone=east"
curl -fsS -u "$auth" -X DELETE "$api/configs?key=orders-demo.yaml"
```

两次成功删除都返回 HTTP 204，终端没有正文。删除配置后仍可在回收站查看保留期内的历史。在服务端终端按 Ctrl+C 停机。

## 下一步

- 运行 [C# 示例](../examples/DemoClient)，接入心跳和订阅。
- 参考[发布流程](releases.md)设置审批、灰度和回滚。
- 通过[核心概念](concepts.md)了解命名空间、租约和灰度，再看[服务发现](discovery.md)怎样控制流量。
- 准备部署时，选择[部署方式](deployment.md)和[数据库](databases.md)。
