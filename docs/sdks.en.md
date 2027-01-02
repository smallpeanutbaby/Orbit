# Java, Go, Python and Node.js SDKs

[简体中文](sdks.md) · **English**

[Home](../README.en.md) · [HTTP API](api.en.md) · [C# client](client.en.md) · [Source](../sdk)

The four SDKs have the same features: read and watch configuration, register an instance and keep it alive, discover services, fail over between nodes, send labels for canary releases, and keep [offline snapshots](#offline-snapshots). [One shared acceptance test](../tests/sdks.py) checks all of them against a real server.

| Language | Minimum version | Third-party dependencies |
| --- | --- | --- |
| [Java](../sdk/java) | Java 17 | Gson |
| [Go](../sdk/go) | Go 1.21 | None |
| [Python](../sdk/python) | Python 3.9 | None. Offline snapshots need cryptography |
| [Node.js](../sdk/node) | Node.js 18, TypeScript types included | None |

## Install

For Python, install `orbithub-client` from PyPI. In your code, import it as `orbithub_client`.

```bash
pip install orbithub-client
```

> The `orbit-client` packages on PyPI and npm belong to other projects and are not clients for Orbit. If you installed an earlier build with that name from source, uninstall it first, then change the import in your code to the new name.

Go fetches the SDK straight from the repository.

```bash
go get github.com/smallpeanutbaby/Orbit/sdk/go@main
```

The Node.js and Java SDKs are not on npm and Maven Central yet. Clone the repository, then pack the SDK into your project or your local Maven repository.

```bash
git clone https://github.com/smallpeanutbaby/Orbit.git
```

```bash
npm pack ./Orbit/sdk/node && npm install ./orbithub-client-0.0.1.tgz
```

```bash
mvn -f Orbit/sdk/java/pom.xml install
```

Then add the dependency to your Java project.

```xml
<dependency>
  <groupId>io.github.smallpeanutbaby</groupId>
  <artifactId>orbit-client</artifactId>
  <version>0.0.1</version>
</dependency>
```

## Examples

Each program publishes a configuration and watches it, registers itself as `orders`, picks one instance by weight, then waits 30 seconds, unregisters and exits. [Start the server](../README.en.md#quick-start) first. If you edit `orders.json` in the console while the program waits, it prints the new content.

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

## Subscribe by pattern

To follow many configurations or services and discover new ones automatically, subscribe with a name that contains `*`. It matches any number of characters. All other characters are case-sensitive. This needs server 0.0.6 or later.

| Language | Watch many configurations | Watch many services |
| --- | --- | --- |
| Java | `client.watchConfigs("app-*.json", (key, config) -> ...)` | `client.watchServices("order-*", (service, instances) -> ...)` |
| Go | `client.WatchConfigs(ctx, orbit.ConfigKey{Key: "app-*.json"}, func(key string, config *orbit.Config) {...})` | `client.WatchServices(ctx, orbit.ServiceQuery{Service: "order-*"}, func(service string, instances []orbit.Instance) {...})` |
| Python | `client.watch_configs("app-*.json", lambda key, config: ...)` | `client.watch_services("order-*", lambda service, instances: ...)` |
| Node.js | `client.watchConfigs('app-*.json', (key, config) => ...)` | `client.watchServices('order-*', (service, instances) => ...)` |

- **Configuration.** Each existing configuration is reported first, then each creation, change and deletion once. A deletion delivers an empty value. Changes made while disconnected are reported after reconnecting.
- **Services.** Each notification covers one service and its complete instance list. The list is empty when the service has no instances. While disconnected, the previous lists stay in place, and recovery works as it does for a single service.
- **Permissions.** You receive only the configurations and services that the account can read. Losing read access to one configuration is reported as a deletion, and the others are not affected.
- **Offline snapshots.** Pattern subscriptions do not use snapshots. Read or watch by name any configuration that the application must have at startup.

## Connection options

| Option | Default | Purpose |
| --- | --- | --- |
| Nodes | Required | One or more root URLs of the same cluster, without a path |
| Username and password | None | The application's service account. Set both. Read them from environment variables or a secret store |
| Namespace and group | `public`, `DEFAULT_GROUP` | Default scope of every call |
| Client ID | None | Decides whether a percentage canary applies. Keep it the same across restarts |
| Labels | None | Used by [canaries that target labels](releases.en.md#target-ips-or-labels), for example `region=hz`. At most 16 |
| Application ID | None | Shown under **Subscriptions** in the console |
| Request timeout | 5 seconds | How long to wait for one node |
| Snapshot directory | Off | Where to keep [offline snapshots](#offline-snapshots) |
| Empty-list protection | Off | [Keep the last list](#empty-list-protection) when the instance list suddenly becomes empty |
| Local override file | Off | [Switch to addresses and configuration in a file](override.en.md) by hand when Orbit is unavailable |

To use another namespace or group, call `client.in("orders", "shop")` in Java. In the other three languages, pass `namespace` and `group` with the call.

## Behaviour during failures

| Situation | What the SDK does |
| --- | --- |
| A node exceeds its [traffic limits](operations.en.md#limit-the-traffic-of-a-node) and returns 429 | Uses the next node at once, also for writes, because the request was not executed. If all nodes reject, subscriptions and renewals retry in the background, and a single call reports 429 |
| A node is unreachable or returns 502, 503 or 504 | Reads and heartbeats try the next node. Other writes change nodes only when the request certainly was not delivered, so nothing runs twice |
| The configuration comes from a [copy kept during a database outage](operations.en.md#keep-working-during-a-database-outage) | Asks the other nodes first. If none has the current content, returns the newest copy with its time in `capturedAt` |
| A node is about to stop, or has more connections than the others | After a [notice to move](operations.en.md#move-long-lived-connections), subscriptions connect to another random node within 0.2 seconds. The known instances are kept and no change is missed |
| Every node is unreachable or returns 429, 502, 503 or 504 | With [offline snapshots](#offline-snapshots) on, returns the configuration and instances from the snapshot. Without a snapshot, reports the error |
| A subscription drops | Reconnects after a random wait of up to 2 seconds, or up to 10 seconds after repeated failures. The last configuration and instance list stay in place, and no empty list is reported |
| The registry comes back after downtime | Removes a known instance only if it has not reappeared within 10 seconds. The time is adjustable |
| The lease has expired | Registers again |
| An administrator changed the weight or metadata | Keeps the administrator's change and continues to renew |
| The process restarts right after a crash | Waits for the old lease to expire before registering, up to 60 seconds. The time is adjustable |
| The connection of an instance closes, with [removal on disconnect](discovery.en.md#remove-an-instance-right-after-a-crash) enabled | Renews and connects again within half a second. With an older server, logs one warning and retries every 30 seconds, and the instance expires with its lease |
| Another process took the address, or the password is no longer valid or the account lacks permission | Stops renewing or watching and reports the error. Fix the cause, then call again |

Errors carry the HTTP status and an [error code](errors.en.md). Status 0 means that no response arrived. Decide by the code and do not parse the message. Reading a missing configuration gives status 404, while a watch delivers an empty value.

Java, Python and Node.js watch in the background and call `onError` (`on_error` in Python) when something fails, or write to the log if you did not pass it. In Go, every `Watch` method blocks until you cancel the context or an error ends them, so run each in its own goroutine.

Configuration reads and service queries can be served from [node memory](architecture.en.md#reads-from-node-memory), with content at most 1 second old. A client that has just written or been notified always reads the new content. Content that another application has just published can take up to 1 second to appear if no notification has arrived.

Notifications run one at a time and in order, so do not wait for long in a callback. Each watch uses one connection. To watch many configuration keys, [subscribe by pattern](#subscribe-by-pattern), which needs only one connection.

## Empty-list protection

A network partition or a mistake can make every instance of a service disappear from the registry while the applications are still running. With empty-list protection on, the SDK keeps using the last list when a watched list suddenly becomes empty, and logs one warning.

| Language | How to enable it |
| --- | --- |
| Java | `OrbitClient.builder(...).emptyProtection(true)` |
| Go | `orbit.Options{EmptyProtection: true}` |
| Python | `OrbitClient(..., empty_protection=True)` |
| Node.js | `new OrbitClient({..., emptyProtection: true})` |

- As soon as a new instance appears, the new list is used. A list that only gets shorter is updated as usual.
- When watching by pattern, each service is protected separately.
- Only watches are affected. Query methods still return the real result of the registry.
- The SDK cannot tell a failure from an intentional shutdown. **After a whole service is really taken offline, running callers keep using the old addresses until they restart.** Protection is therefore off by default. Enable it only when callers can handle failed connections.

## Offline snapshots

By default, an application that starts while Orbit is unreachable cannot read its configuration or find instances. Set a snapshot directory and the SDK encrypts and saves what it reads and watches. If Orbit is unreachable at the next start, the SDK uses the snapshot first.

| Language | How to turn it on |
| --- | --- |
| Java | `OrbitClient.builder(...).snapshots(Path.of("/var/lib/orders/orbit"))` |
| Go | `orbit.Options{SnapshotDir: "/var/lib/orders/orbit"}` |
| Python | `OrbitClient(..., snapshot_dir="/var/lib/orders/orbit")` |
| Node.js | `new OrbitClient({..., snapshotDir: '/var/lib/orders/orbit'})` |

Python also needs a dependency for the encryption.

```bash
pip install "orbithub-client[snapshots]"
```

- **When it is used.** Only when every node is unreachable or returns 429, 502, 503 or 504. The configuration then has a `capturedAt` value with the time it was read. Instance lists carry no such mark, so handle failed connections as usual.
- **Watching.** At start, the watch delivers the content of the snapshot first, then any change once the connection is back. Instances from the snapshot are treated like instances received before a disconnection: they stay for 10 seconds after recovery so that they can register again.
- **When it is discarded.** The SDK deletes a snapshot as soon as a read shows that the configuration was deleted, the password is no longer valid, or the account lacks permission. Publishing or deleting a configuration with the same client also deletes its old snapshot, and the next read saves a new one. Snapshots do not expire. Your application decides from `capturedAt` whether old content is acceptable.
- **Encryption.** Content is encrypted with AES-256-GCM. The key is derived from the account password, so there is no extra key to manage. After you change the password, username or node addresses, old snapshots no longer work. One successful read from Orbit creates them again.
- **Directory.** Give each application its own directory. New directories and files are accessible only to the current user. To keep snapshots when a container is recreated, put the directory on a persistent volume.

A disk failure, such as a full disk, only writes a warning to the log and does not affect normal reads.

## Differences from the C# client

Only the [C# client](client.en.md) has the features below. Other languages can call the [HTTP API](api.en.md).

- A cluster ID check before use
- Batch instance management and changes to a service's protection threshold
- Framework integration such as `IConfiguration` and `HttpClient`. For Spring, Gin and similar frameworks, connect the SDK yourself
