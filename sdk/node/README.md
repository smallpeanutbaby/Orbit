# orbithub-client

[Orbit](https://smallpeanutbaby.github.io/Orbit/) 服务注册与配置中心的 Node.js 客户端，可以读取和监听配置、注册实例并自动续约、发现服务。没有第三方依赖，附带 TypeScript 类型。

Node.js client for the [Orbit](https://smallpeanutbaby.github.io/Orbit/en/) service registry and configuration center: read and watch configuration, register instances and keep them alive, and discover services. It has no third-party dependencies and includes TypeScript types. **The English guide follows the Chinese one.**

---

# 中文说明

## 安装

需要 Node.js 18 或更高版本，以及一个可访问的 Orbit 服务端。这个包还没有发布到 npm，请在自己的项目目录中克隆 Orbit 仓库，再打包并安装。

```bash
npm pack ./Orbit/sdk/node && npm install ./orbithub-client-0.0.1.tgz
```

这个包只提供 ES 模块，请使用 `import`。

## 示例

下面的程序先发布一份配置并监听它，再把自己注册为 `orders`，按权重选出一个实例，等待 30 秒后注销退出。等待期间在控制台修改 `orders.json`，终端会打印新内容。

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

- 账号和密码是应用在 Orbit 中的服务账号，在控制台的“账号与授权”中创建。生产环境请使用 HTTPS。
- 同一集群有多个节点时，把根地址都放进数组，客户端会自动切换。
- `clientId` 和 `labels` 决定灰度发布时读到哪个版本，不使用灰度时可以省略。

## 处理错误

```js
import {OrbitError} from 'orbithub-client';

try {
  console.log((await client.getConfig('missing.json')).content);
} catch (error) {
  if (!(error instanceof OrbitError)) throw error;
  console.log(error.status, error.code);
}

const services = client.watchService('orders', instances => console.log(instances.map(item => item.address)),
  {onError: error => console.error('watch ended:', error)});
services.close();
```

- 读取不存在的配置会得到状态码 404，监听时则收到 `null`。状态码 0 表示没有收到响应。请按错误码判断原因，不要解析错误消息。
- 网络中断后，订阅自动重连，续约自动恢复，期间保留最后的内容。密码失效或没有权限时停止，并调用 `onError`。没有传入 `onError` 时写入 `console.error`。
- 通知按顺序逐个执行，回调中请不要长时间等待。
- 用 `watchConfigs` 和 `watchServices` 可以按 `app-*.json` 这样的模式监听一批配置或服务，需要服务端 0.0.6 或更高版本。

## 离线快照

默认情况下，应用启动时连不上 Orbit 就读不到配置和实例。指定快照目录后，客户端会加密保存读到的内容，重启时连不上 Orbit 就先用快照。

```js
const client = new OrbitClient({
  nodes: ['http://127.0.0.1:8848'],
  username: process.env.ORBIT_USERNAME,
  password: process.env.ORBIT_PASSWORD,
  snapshotDir: '/var/lib/orders/orbit'
});
```

快照内容的 `capturedAt` 不为空，值为取得内容的时间。每个应用请使用独立的目录。

连接选项、故障时的行为和其他语言的用法，见[完整说明](https://smallpeanutbaby.github.io/Orbit/docs/sdks.html)。

# English guide

## Install

You need Node.js 18 or later and a running Orbit server. This package is not on npm yet. Clone the Orbit repository into your project directory, then pack and install it.

```bash
npm pack ./Orbit/sdk/node && npm install ./orbithub-client-0.0.1.tgz
```

The package provides ES modules only, so use `import`.

## Example

This program publishes a configuration and watches it, registers itself as `orders`, picks one instance by weight, then waits 30 seconds, unregisters and exits. If you edit `orders.json` in the console while it waits, it prints the new content.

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

- The username and password belong to the application's service account in Orbit. Create it in the console under Accounts & access. Use HTTPS in production.
- If the cluster has several nodes, list all of their root addresses. The client switches between them automatically.
- `clientId` and `labels` decide which version the application reads during a canary release. Leave them out if you don't use canary releases.

## Handle errors

```js
import {OrbitError} from 'orbithub-client';

try {
  console.log((await client.getConfig('missing.json')).content);
} catch (error) {
  if (!(error instanceof OrbitError)) throw error;
  console.log(error.status, error.code);
}

const services = client.watchService('orders', instances => console.log(instances.map(item => item.address)),
  {onError: error => console.error('watch ended:', error)});
services.close();
```

- Reading a missing configuration gives status 404, while a watch delivers `null`. Status 0 means that no response arrived. Decide by the code and do not parse the message.
- After a network failure, watches reconnect, leases recover, and the last content stays in place meanwhile. They stop and call `onError` if the password is no longer valid or the account lacks permission. Without `onError`, errors go to `console.error`.
- Notifications run one at a time and in order, so do not wait for long in a callback.
- `watchConfigs` and `watchServices` watch many configurations or services by a pattern such as `app-*.json`. They need server 0.0.6 or later.

## Offline snapshots

By default, an application that starts while Orbit is unreachable cannot read its configuration or find instances. Set a snapshot directory and the client encrypts and saves what it reads. If Orbit is unreachable at the next start, it uses the snapshot first.

```js
const client = new OrbitClient({
  nodes: ['http://127.0.0.1:8848'],
  username: process.env.ORBIT_USERNAME,
  password: process.env.ORBIT_PASSWORD,
  snapshotDir: '/var/lib/orders/orbit'
});
```

Configuration from a snapshot has a `capturedAt` value with the time it was read. Give each application its own directory.

For connection options, failure behavior and other languages, see the [full guide](https://smallpeanutbaby.github.io/Orbit/en/docs/sdks.html).
