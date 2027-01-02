# orbithub-client

[Orbit](https://smallpeanutbaby.github.io/Orbit/) 服务注册与配置中心的 Python 客户端，可以读取和监听配置、注册实例并自动续约、发现服务。除离线快照的加密外，只使用标准库。

Python client for the [Orbit](https://smallpeanutbaby.github.io/Orbit/en/) service registry and configuration center: read and watch configuration, register instances and keep them alive, and discover services. It uses only the standard library, except for encrypting offline snapshots. **The English guide follows the Chinese one.**

---

# 中文说明

## 安装

需要 Python 3.9 或更高版本，以及一个可访问的 Orbit 服务端。

```bash
pip install orbithub-client
```

导入名是 `orbithub_client`。

## 示例

下面的程序先发布一份配置并监听它，再把自己注册为 `orders`，按权重选出一个实例，等待 30 秒后注销退出。等待期间在控制台修改 `orders.json`，终端会打印新内容。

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

- 账号和密码是应用在 Orbit 中的服务账号，在控制台的“账号与授权”中创建。生产环境请使用 HTTPS。
- 同一集群有多个节点时，把根地址都放进数组，客户端会自动切换。
- `client_id` 和 `labels` 决定灰度发布时读到哪个版本，不使用灰度时可以省略。

## 处理错误

```python
from orbithub_client import OrbitError

try:
    print(client.get_config("missing.json").content)
except OrbitError as error:
    print(error.status, error.code)

watch = client.watch_service("orders", lambda instances: print([item.address for item in instances]),
                             on_error=lambda error: print("watch ended:", error))
watch.close()
```

- 读取不存在的配置会得到状态码 404，监听时则收到 `None`。状态码 0 表示没有收到响应。请按错误码判断原因，不要解析错误消息。
- 网络中断后，订阅自动重连，续约自动恢复，期间保留最后的内容。密码失效或没有权限时停止，并调用 `on_error`。没有传入 `on_error` 时写入日志。
- 通知按顺序逐个执行，回调中请不要长时间等待。
- 用 `watch_configs` 和 `watch_services` 可以按 `app-*.json` 这样的模式监听一批配置或服务，需要服务端 0.0.6 或更高版本。

## 离线快照

默认情况下，应用启动时连不上 Orbit 就读不到配置和实例。指定快照目录后，客户端会加密保存读到的内容，重启时连不上 Orbit 就先用快照。

先安装加密用的依赖，再指定目录。

```bash
pip install "orbithub-client[snapshots]"
```

```python
client = OrbitClient(["http://127.0.0.1:8848"], os.environ["ORBIT_USERNAME"], os.environ["ORBIT_PASSWORD"],
                     snapshot_dir="/var/lib/orders/orbit")
```

快照内容的 `captured_at` 不为空，值为取得内容的时间。每个应用请使用独立的目录。

连接选项、故障时的行为和其他语言的用法，见[完整说明](https://smallpeanutbaby.github.io/Orbit/docs/sdks.html)。

# English guide

## Install

You need Python 3.9 or later and a running Orbit server.

```bash
pip install orbithub-client
```

The import name is `orbithub_client`.

## Example

This program publishes a configuration and watches it, registers itself as `orders`, picks one instance by weight, then waits 30 seconds, unregisters and exits. If you edit `orders.json` in the console while it waits, it prints the new content.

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

- The username and password belong to the application's service account in Orbit. Create it in the console under Accounts & access. Use HTTPS in production.
- If the cluster has several nodes, list all of their root addresses. The client switches between them automatically.
- `client_id` and `labels` decide which version the application reads during a canary release. Leave them out if you don't use canary releases.

## Handle errors

```python
from orbithub_client import OrbitError

try:
    print(client.get_config("missing.json").content)
except OrbitError as error:
    print(error.status, error.code)

watch = client.watch_service("orders", lambda instances: print([item.address for item in instances]),
                             on_error=lambda error: print("watch ended:", error))
watch.close()
```

- Reading a missing configuration gives status 404, while a watch delivers `None`. Status 0 means that no response arrived. Decide by the code and do not parse the message.
- After a network failure, watches reconnect, leases recover, and the last content stays in place meanwhile. They stop and call `on_error` if the password is no longer valid or the account lacks permission. Without `on_error`, errors go to the log.
- Notifications run one at a time and in order, so do not wait for long in a callback.
- `watch_configs` and `watch_services` watch many configurations or services by a pattern such as `app-*.json`. They need server 0.0.6 or later.

## Offline snapshots

By default, an application that starts while Orbit is unreachable cannot read its configuration or find instances. Set a snapshot directory and the client encrypts and saves what it reads. If Orbit is unreachable at the next start, it uses the snapshot first.

Install the dependency for the encryption, then set the directory.

```bash
pip install "orbithub-client[snapshots]"
```

```python
client = OrbitClient(["http://127.0.0.1:8848"], os.environ["ORBIT_USERNAME"], os.environ["ORBIT_PASSWORD"],
                     snapshot_dir="/var/lib/orders/orbit")
```

Configuration from a snapshot has a `captured_at` value with the time it was read. Give each application its own directory.

For connection options, failure behavior and other languages, see the [full guide](https://smallpeanutbaby.github.io/Orbit/en/docs/sdks.html).
