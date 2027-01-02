# 用 Java、Go、Python 和 Node.js 接入

**简体中文** · [English](sdks.en.md)

[返回首页](../README.md) · [HTTP API](api.md) · [C# 客户端](client.md) · [源码](../sdk)

四个 SDK 的功能相同，都能读取和监听配置、注册实例并自动续约、发现服务，也支持多节点切换、灰度标签和[离线快照](#离线快照)。它们由[同一套验收测试](../tests/sdks.py)对照真实服务端验证。

| 语言 | 最低版本 | 第三方依赖 |
| --- | --- | --- |
| [Java](../sdk/java) | Java 17 | Gson |
| [Go](../sdk/go) | Go 1.21 | 无 |
| [Python](../sdk/python) | Python 3.9 | 无。离线快照需要 cryptography |
| [Node.js](../sdk/node) | Node.js 18，附 TypeScript 类型 | 无 |

## 安装

Python 的包名是 `orbithub-client`，从 PyPI 安装。代码中的导入名是 `orbithub_client`。

```bash
pip install orbithub-client
```

> PyPI 和 npm 上的 `orbit-client` 属于其他项目，不是 Orbit 的客户端。以前从源码安装过同名旧版的，请先卸载，再把代码中的导入名改为新名称。

Go 直接从仓库获取。

```bash
go get github.com/smallpeanutbaby/Orbit/sdk/go@main
```

Node.js 和 Java 的 SDK 还没有发布到 npm 和 Maven Central，需要先克隆仓库，再打包到自己的项目或本机的 Maven 仓库。

```bash
git clone https://github.com/smallpeanutbaby/Orbit.git
```

```bash
npm pack ./Orbit/sdk/node && npm install ./orbithub-client-0.0.1.tgz
```

```bash
mvn -f Orbit/sdk/java/pom.xml install
```

然后在 Java 项目中添加依赖。

```xml
<dependency>
  <groupId>io.github.smallpeanutbaby</groupId>
  <artifactId>orbit-client</artifactId>
  <version>0.0.1</version>
</dependency>
```

## 示例

下面的程序先发布一份配置并监听它，再把自己注册为 `orders`，按权重选出一个实例，等待 30 秒后注销退出。运行前请先[启动服务端](../README.md#快速启动)。等待期间在控制台修改 `orders.json`，终端会打印新内容。

### Java

```java
import io.github.smallpeanutbaby.orbit.Instance;
import io.github.smallpeanutbaby.orbit.InstanceOptions;
import io.github.smallpeanutbaby.orbit.OrbitClient;
import java.util.Map;

public class Main {
    public static void main(String[] args) throws InterruptedException {
        var client = OrbitClient.builder("http://127.0.0.1:8848")
            .credentials(System.getenv("ORBIT_USERNAME"), System.getenv("ORBIT_PASSWORD"))
            .clientId("orders-1")
            .label("region", "hz")
            .build();

        client.putConfig("orders.json", "{\"maxItems\": 20}", "json", null);
        try (var watch = client.watchConfig("orders.json", config ->
                 System.out.println("config: " + config.map(c -> c.content()).orElse("deleted")));
             var self = client.register(InstanceOptions.of("orders", "127.0.0.1", 8080)
                 .withMetadata(Map.of("version", "1.0")))) {
            Instance.pick(client.discover("orders"))
                .ifPresent(target -> System.out.println("call http://" + target.address() + "/"));
            Thread.sleep(30_000);
        }
    }
}
```

### Go

```go
package main

import (
	"context"
	"fmt"
	"log"
	"os"
	"time"

	orbit "github.com/smallpeanutbaby/Orbit/sdk/go"
)

func main() {
	client, err := orbit.New(orbit.Options{
		Nodes:    []string{"http://127.0.0.1:8848"},
		Username: os.Getenv("ORBIT_USERNAME"),
		Password: os.Getenv("ORBIT_PASSWORD"),
		ClientID: "orders-1",
		Labels:   map[string]string{"region": "hz"},
	})
	if err != nil {
		log.Fatal(err)
	}
	ctx, stop := context.WithTimeout(context.Background(), 30*time.Second)
	defer stop()

	key := orbit.ConfigKey{Key: "orders.json"}
	if _, err := client.PutConfig(ctx, key, `{"maxItems": 20}`, orbit.PutOptions{Format: "json"}); err != nil {
		log.Fatal(err)
	}
	go func() {
		err := client.WatchConfig(ctx, key, func(config *orbit.Config) {
			if config == nil {
				fmt.Println("config: deleted")
				return
			}
			fmt.Println("config:", config.Content)
		})
		if ctx.Err() == nil {
			log.Println("watch ended:", err)
		}
	}()

	self, err := client.Register(ctx, orbit.InstanceOptions{Service: "orders", IP: "127.0.0.1", Port: 8080,
		Metadata: map[string]string{"version": "1.0"}})
	if err != nil {
		log.Fatal(err)
	}
	defer self.Close(context.Background())

	instances, err := client.Discover(ctx, orbit.ServiceQuery{Service: "orders"})
	if err != nil {
		log.Println(err)
	} else if target, ok := orbit.Pick(instances); ok {
		fmt.Println("call http://" + target.Address() + "/")
	}
	<-ctx.Done()
}
```

### Python

```python
import os
import time

from orbithub_client import OrbitClient

client = OrbitClient(["http://127.0.0.1:8848"], os.environ.get("ORBIT_USERNAME"),
                     os.environ.get("ORBIT_PASSWORD"), client_id="orders-1", labels={"region": "hz"})

client.put_config("orders.json", '{"maxItems": 20}', format="json")

with client.watch_config("orders.json", lambda config: print("config:", config.content if config else "deleted")), \
        client.register("orders", "127.0.0.1", 8080, metadata={"version": "1.0"}):
    target = client.pick(client.discover("orders"))
    if target:
        print(f"call http://{target.address}/")
    time.sleep(30)
```

### Node.js

```js
import {setTimeout as sleep} from 'node:timers/promises';
import {OrbitClient} from 'orbithub-client';

const client = new OrbitClient({
  nodes: ['http://127.0.0.1:8848'],
  username: process.env.ORBIT_USERNAME,
  password: process.env.ORBIT_PASSWORD,
  clientId: 'orders-1',
  labels: {region: 'hz'}
});

await client.putConfig('orders.json', '{"maxItems": 20}', {format: 'json'});
const watch = client.watchConfig('orders.json', config => console.log('config:', config?.content ?? 'deleted'));
const self = await client.register({service: 'orders', ip: '127.0.0.1', port: 8080, metadata: {version: '1.0'}});

const target = OrbitClient.pick(await client.discover('orders'));
if (target) console.log(`call http://${target.address}/`);
await sleep(30000);

await self.close();
watch.close();
```

## 按模式订阅

要同时跟踪一批配置或服务，并自动发现以后新增的，用带 `*` 的名称订阅。`*` 匹配任意长度的字符，其余字符区分大小写。需要服务端 0.0.6 或更高版本。

| 语言 | 监听一批配置 | 监听一批服务 |
| --- | --- | --- |
| Java | `client.watchConfigs("app-*.json", (key, config) -> ...)` | `client.watchServices("order-*", (service, instances) -> ...)` |
| Go | `client.WatchConfigs(ctx, orbit.ConfigKey{Key: "app-*.json"}, func(key string, config *orbit.Config) {...})` | `client.WatchServices(ctx, orbit.ServiceQuery{Service: "order-*"}, func(service string, instances []orbit.Instance) {...})` |
| Python | `client.watch_configs("app-*.json", lambda key, config: ...)` | `client.watch_services("order-*", lambda service, instances: ...)` |
| Node.js | `client.watchConfigs('app-*.json', (key, config) => ...)` | `client.watchServices('order-*', (service, instances) => ...)` |

- **配置。** 先逐个通知已有的配置，之后新建、修改和删除各通知一次。删除时内容为空值。断线期间的变化在重连后补发。
- **服务。** 每次通知一个服务和它的完整实例列表。服务没有实例时列表为空。断线期间保留原来的列表，恢复后的处理与订阅单个服务相同。
- **权限。** 只会收到账号能读取的配置和服务。失去某个配置的读取权限时按删除通知，其余配置不受影响。
- **离线快照。** 按模式订阅不使用快照。启动时必须读到的配置，请按名称读取或监听。

## 连接选项

| 选项 | 默认值 | 用途 |
| --- | --- | --- |
| 节点地址 | 必填 | 同一集群的一个或多个根地址，不能带路径 |
| 用户名和密码 | 无 | 应用的服务账号，须同时填写。请从环境变量或密钥服务读取 |
| 命名空间、分组 | `public`、`DEFAULT_GROUP` | 各操作的默认范围 |
| 客户端标识 | 无 | 按比例灰度时决定是否命中，重启后应保持不变 |
| 标签 | 无 | [按标签灰度](releases.md#指定-ip-或标签)时使用，例如 `region=hz`，最多 16 个 |
| 应用编码 | 无 | 显示在控制台的 **订阅与监听** 中 |
| 请求超时 | 5 秒 | 单个节点的等待时间 |
| 快照目录 | 不启用 | 保存[离线快照](#离线快照)的目录 |
| 推空保护 | 关闭 | 实例列表突然变空时[继续使用最后一份](#推空保护) |
| 本地应急文件 | 不启用 | Orbit 不可用时，[手动改用文件中的地址和配置](override.md) |

访问其他命名空间或分组时，Java 用 `client.in("orders", "shop")`，另外三种语言在调用时传入 `namespace` 和 `group`。

## 出现故障时的行为

| 情况 | SDK 的处理 |
| --- | --- |
| 节点超出[流量上限](operations.md#限制节点的流量)，返回 429 | 立即换下一个节点，写入也可以换，因为请求没有执行。全部节点都限流时，订阅和续约在后台重试，单次调用报告 429 |
| 节点连不上，或返回 502、503、504 | 读取和心跳换下一个节点重试。其他写入只在确定没有送达时才换节点，避免重复执行 |
| 配置来自[数据库中断期间的副本](operations.md#数据库中断时继续工作) | 先询问其他节点，都没有当前内容时返回最新的副本，并给出副本的时间 `capturedAt` |
| 节点准备停机，或连接比其他节点多 | 收到[迁移通知](operations.md#迁移长连接)后，订阅在 0.2 秒内随机改连另一个节点，期间保留原来的实例，不会漏掉变更 |
| 所有节点都连不上，或都返回 429、502、503、504 | 启用[离线快照](#离线快照)后返回快照中的配置和实例，没有快照时报告错误 |
| 订阅断开 | 随机等待后自动重连，首次不超过 2 秒，连续失败时不超过 10 秒。期间保留最后的配置和实例列表，不会通知空列表 |
| 注册中心停机后恢复 | 原有实例在 10 秒内没有重新出现才从列表中移除，时间可以调整 |
| 租约已经过期 | 自动重新注册 |
| 管理员修改了权重或元数据 | 保留管理员的修改，继续续约 |
| 进程崩溃后马上重启 | 等待旧租约过期后再注册，最多 60 秒，时间可以调整 |
| 代表实例的连接断开（[开启断线移除](discovery.md#进程崩溃后立即移除)时） | 在半秒内续约并重新连接。服务端版本较旧时写一条警告日志，每 30 秒重试，实例按租约过期 |
| 地址已被其他进程占用、密码失效或没有权限 | 停止续约或订阅，并报告错误。需要处理原因后重新调用 |

错误带有 HTTP 状态码和[错误码](errors.md)，状态码 0 表示没有收到响应。请按错误码判断原因，不要解析错误消息。读取不存在的配置会得到状态码 404，监听时则收到空值。

Java、Python 和 Node.js 在后台监听，出错时调用传入的 `onError`（Python 为 `on_error`），没有传入则写入日志。Go 的各个 `Watch` 方法会一直阻塞，直到取消上下文或出错返回，请放在单独的 goroutine 中。

读取配置和查询服务可以由[节点内存](architecture.md#节点内存中的读取)响应，内容最多是 1 秒前的。同一个客户端写入后，以及收到通知后，立即读取一定得到新内容。其他应用刚发布的内容，在没有收到通知时可能晚 1 秒才能读到。

通知按顺序逐个执行，回调中请不要长时间等待。每次监听占用一个连接，监听大量配置键时，可以[按模式订阅](#按模式订阅)，只占用一个连接。

## 推空保护

网络隔离或误操作可能使一个服务的全部实例同时从注册中心消失，而应用仍在正常运行。开启推空保护后，监听到的列表突然变空时，SDK 继续使用最后一份列表，并写入一条警告日志。

| 语言 | 启用方式 |
| --- | --- |
| Java | `OrbitClient.builder(...).emptyProtection(true)` |
| Go | `orbit.Options{EmptyProtection: true}` |
| Python | `OrbitClient(..., empty_protection=True)` |
| Node.js | `new OrbitClient({..., emptyProtection: true})` |

- 出现新的实例后立即使用新列表。列表只是变短时照常更新，不受影响。
- 按模式监听时，每个服务单独保护。
- 只影响监听。查询实例的方法仍然返回注册中心的真实结果。
- SDK 无法区分故障和有意下线。**整个服务确实下线后，正在运行的调用方仍会访问旧地址，直到重启。** 因此默认关闭，请只在调用方能处理连接失败时开启。

## 离线快照

默认情况下，应用启动时如果连不上 Orbit，就读不到配置和实例。指定一个快照目录后，SDK 会把读到和监听到的内容加密保存，重启时连不上 Orbit 就先用快照。

| 语言 | 启用方式 |
| --- | --- |
| Java | `OrbitClient.builder(...).snapshots(Path.of("/var/lib/orders/orbit"))` |
| Go | `orbit.Options{SnapshotDir: "/var/lib/orders/orbit"}` |
| Python | `OrbitClient(..., snapshot_dir="/var/lib/orders/orbit")` |
| Node.js | `new OrbitClient({..., snapshotDir: '/var/lib/orders/orbit'})` |

Python 还要安装加密用的依赖。

```bash
pip install "orbithub-client[snapshots]"
```

- **什么时候使用。** 所有节点都连不上，或都返回 429、502、503、504 时才用快照。配置的 `capturedAt` 不为空，值为取得内容的时间。实例列表没有这个标记，请照常处理连接失败。
- **监听。** 启动时先通知快照中的内容，恢复连接后内容有变化再通知。快照中的实例和断线前收到的实例一样，恢复后保留 10 秒，等待它们重新注册。
- **什么时候作废。** 读到配置已删除、密码失效或没有权限时，对应的快照立即删除。用同一个客户端发布或删除配置后，旧快照也会删除，下次读取时重新保存。快照没有有效期，能否使用旧内容由应用按 `capturedAt` 判断。
- **加密。** 内容用 AES-256-GCM 加密，密钥由账号的密码派生，不需要另外保管。更换密码、用户名或节点地址后，旧快照不再可用，连上 Orbit 读取一次即可重新生成。
- **目录。** 每个应用使用独立的目录，新建的目录和文件只允许当前用户访问。容器重建后仍要使用快照时，请把目录放在持久卷上。

磁盘写满等故障只会写入警告日志，不影响正常读取。

## 与 C# 客户端的差别

以下功能目前只有 [C# 客户端](client.md)提供，其他语言可以调用 [HTTP API](api.md)。

- 连接前核对集群 ID
- 批量管理实例，以及修改服务的保护阈值
- 与 `IConfiguration`、`HttpClient` 这类框架集成。Spring、Gin 等框架需要自行接入
