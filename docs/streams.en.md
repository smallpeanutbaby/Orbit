# Live subscriptions and watches

[简体中文](streams.md) · **English**

[Console](console.en.md) · [Applications](applications.en.md) · [C# client](client.en.md) · [HTTP contract](openapi.en.yaml)

Use Server-Sent Events (SSE) to track available endpoints for one service or the current revision of one configuration. The server sends the current view immediately when a connection opens. After that it pushes only when the state changes. A service subscription can receive the complete list each time or only the instances that changed. To watch several configuration keys at once, use the batch long-polling endpoint.

![Subscriptions filtered by service to show connected clients](images/subscriptions.en.png)

## Observe a change locally

Start Orbit locally as described on the [home page](../README.en.md). Run the following command in another terminal, from the repository root. The `-N` option disables curl's output buffering. The examples use the administrator account. Other accounts need the matching read or write access, and only administrators can query the subscription directory.

```bash
auth="admin:$(cat src/Orbit/data/admin-password)"
curl -fsSN -u "$auth" 'http://127.0.0.1:8848/api/v1/configs/stream?key=checkout&appId=shop-web&clientId=web-01'
```

If the configuration is missing, the first frame contains `revision` 0 and `deleted` true. Leave the terminal open. In a second terminal, inspect the subscription directory and create the configuration.

```bash
api=http://127.0.0.1:8848/api/v1
auth="admin:$(cat src/Orbit/data/admin-password)"
curl -fsS -u "$auth" "$api/subscriptions?kind=config&appId=shop-web"
curl -fsS -u "$auth" -X PUT "$api/configs" -H 'Content-Type: application/json' \
  -d '{"key":"checkout","expectedRevision":0,"content":"enabled"}'
```

The first terminal receives `event: config` with `namespaceId`, `group`, `key`, `revision`, and `deleted`. Fetch the content separately using the same `clientId` to ensure the same canary assignment. Press Ctrl+C to stop the watch and check the directory again. The subscription disappears. Delete the test configuration in the console when you finish.

Open another terminal to watch a service. Register, enable, disable, or deregister an `orders` instance in Orbit, then compare `items` in the first frame and subsequent updates.

```bash
auth="admin:$(cat src/Orbit/data/admin-password)"
curl -fsSN -u "$auth" 'http://127.0.0.1:8848/api/v1/services/stream?service=orders&appId=shop-web&availableOnly=true'
```

## Receive only the instances that changed

By default, every change pushes the complete instance list. For services with many instances or subscribers, add `incremental=true` to receive only what changed. The C# SDK does this by default and needs no configuration.

```bash
auth="admin:$(cat src/Orbit/data/admin-password)"
curl -fsSN -u "$auth" 'http://127.0.0.1:8848/api/v1/services/stream?service=orders&availableOnly=true&incremental=true'
```

The first event on each connection is still `service` with the complete list. Later changes arrive as `service-changes`.

```text
event: service-changes
data: {"service":"orders","updated":[{"zone":"east","ip":"10.0.0.8","port":8080,"stateTag":"..."}],"removed":[{"zone":"east","ip":"10.0.0.3","port":8080}],"total":12}
```

Follow these rules when you write your own client.

1. On `service`, replace the whole local list with `items`. The server also sends the complete list when more than half of the instances changed.
2. On `service-changes`, first delete the instances in `removed` by `zone`, `ip`, and `port`. Then add or overwrite the instances in `updated`. Each of them has the same fields as in the complete list. The example above leaves some out.
3. The number of local instances must equal `total`. If it does not, reconnect to get the complete list again.
4. Discard the local list after a disconnect. Do not apply changes from a new connection to the old list.

Instances that no longer match `zones` or `availableOnly` also appear in `removed`. Routine heartbeats push nothing, so unchanged instances keep an older `lastBeat`.

## Subscribe to many services or configurations by pattern

When services or configurations come and go often, use `pattern` instead of a single name. Services registered later and configurations created later join automatically, without a new subscription. This needs server 0.0.6 or later.

```bash
auth="admin:$(cat src/Orbit/data/admin-password)"
curl -fsSN -u "$auth" 'http://127.0.0.1:8848/api/v1/services/stream?pattern=order-*&availableOnly=true&incremental=true'
```

```bash
auth="admin:$(cat src/Orbit/data/admin-password)"
curl -fsSN -u "$auth" 'http://127.0.0.1:8848/api/v1/configs/stream?pattern=app-*.json'
```

`*` matches any number of characters. It can appear anywhere and more than once. All other characters are case-sensitive. A lone `*` covers the whole group. The namespace and group cannot contain `*`.

| Event | When it arrives | Content |
| --- | --- | --- |
| `service`, `service-changes` | One for each matching service, then only for services that changed | Same as for a single service. The `service` field tells them apart |
| `services` | After the first full set of instances, and whenever matching services appear or disappear | `names` lists every current service. Services missing from it have no instances left, so remove them locally |
| `configs` | Once after the connection opens | `items` lists the key and revision of every match. After reconnecting, compare it with your local state to find what was created, changed or deleted in the meantime |
| `config` | On each later creation, change, canary or deletion | Same as for a single key. The `key` field tells them apart |

- **Permissions.** An account receives only the services and configurations it can read. Other matching names never appear. Without any read access in the group, the request returns 403. After a permission change, newly allowed names join automatically and revoked names are treated as deleted.
- **Directory.** One pattern subscription takes one row, with `pattern` set to true. Filtering by name also lists the pattern subscriptions that cover it.
- **Volume.** One connection receives everything that matches. A broad pattern such as `*` receives every change in the group. Use a more specific one if you need only a few services.

## See which configuration version each client has

Available from 0.0.7. The directory records the configuration revision that each watcher received. After a publication, use it to confirm which clients were notified.

```bash
auth="admin:$(cat src/Orbit/data/admin-password)"
curl -fsS -u "$auth" 'http://127.0.0.1:8848/api/v1/subscriptions?kind=config&group=DEFAULT_GROUP&name=checkout'
```

```json
{
  "total": 3, "page": 1, "pageSize": 50,
  "items": [{"clientId": "shop-web-1", "revision": 42, "state": "current"}],
  "versions": [
    {"revision": 42, "clients": 2, "state": "current"},
    {"revision": 41, "clients": 1, "state": "behind"}
  ],
  "latest": 42
}
```

The example lists only the fields related to versions.

| `state` | Meaning |
| --- | --- |
| `current` | Equals the stable version |
| `canary` | An active canary version |
| `behind` | Neither the stable version nor an active canary. Usually the client has not received the latest content yet |
| `null` | No revision is recorded |

- **Summary.** With `kind=config`, `group`, and `name`, the response contains `versions` and `latest`. The counts include connections on other pages. Both are `null` for other queries.
- **Delay.** The revision is written together with the renewal of the connection and is visible within about 5 seconds after the notification. `behind` right after a publication is normal. Investigate only if it lasts.
- **What it means.** For an SSE connection, this is the revision Orbit has sent. For long polling, it is the revision the client stated in its request. Use the logs or metrics of the application to confirm that it uses the new value.
- **No revision.** Service subscriptions, clients that watch a pattern, and connections on nodes before 0.0.7 show `null`. Programs that read a configuration once do not appear in the directory.
- **Console.** Select **Watchers** in the configuration list to see the number of clients per version. Each row shows the version of that client.

## Compression and reconnecting

The complete list of a service can reach several hundred KB. If the request sends `Accept-Encoding: gzip`, a service subscription returns `Content-Encoding: gzip`, and each event can be decompressed as soon as it is written. Configuration subscriptions carry only a revision and are not compressed.

Follow these rules in your own client.

- Decompress while you receive, for example with the streaming interface of zlib. Some libraries wait until a buffer is full, which delays events.
- A connection has no end, so there is no gzip checksum when it closes. If the library reports incomplete content, treat it as a normal disconnect.
- Wait a random time before you reconnect, and wait longer after repeated failures. If all clients reconnect at once, a node is overloaded as soon as it starts.
- A 429 while connecting means that this node has reached its [limit of long-lived connections](operations.en.md#limit-the-traffic-of-a-node). Use another node.
- A `retry` field means that the node is about to stop, or has more connections than the others. Pick a random moment within the given number of milliseconds and connect to another node. The field arrives with a `ping` event, and the server closes the connection about 1 second later.

The SDKs already do this without any setting. The first wait is 0.1 to 2 seconds. After repeated failures, the upper limit becomes 4, 8, and then 10 seconds. The last known instances are kept in the meantime. For measurements, see [Mass reconnects to a large service](performance.en.md#mass-reconnects-to-a-large-service).

## Integrate with a C# application

In the [client setup example](client.en.md), set `appId` to the application code in Applications and `clientId` to a stable identifier for canary assignment. Both are optional. Run the following loops independently. Handle errors and cancellation separately in each loop. You can cancel a shared token when the application shuts down.

```csharp
await foreach (var state in orbit.Services.StreamAsync("orders", zones: ["east"], ct: ct))
{
    if (state.IsStale)
    {
        Console.WriteLine("Disconnected. Pausing new traffic.");
        continue;
    }
    Console.WriteLine($"Available endpoints: {state.Value.Count}");
}
```

```csharp
var key = new ConfigKey("checkout");

async Task ReloadAsync()
{
    try
    {
        var current = await orbit.Configs.ReadAsync(key, ct);
        Console.WriteLine($"Revision {current.Value.Revision}, stale: {current.IsStale}");
    }
    catch (OrbitException ex) when (ex.Code == OrbitErrorCodes.ConfigNotFound)
    {
        Console.WriteLine("Missing configuration. Applying the default policy.");
    }
}

// No notification arrives until the stream connects, so read once first. With offline snapshots, this also starts from the old version during an outage.
await ReloadAsync();
await foreach (var change in orbit.Configs.StreamAsync(key, ct))
    await ReloadAsync();
```

- `Services.StreamAsync` defaults to `availableOnly=true`. It delivers only healthy, enabled instances with positive weights. While the [protection threshold](api.en.md#protection-threshold) of a service is in effect, it also delivers unhealthy instances, and `protected` is true in the event. On disconnection, it emits one empty list with `IsStale=true`. After reconnecting, it emits the current routing table. If your application allows stale data during an outage, explicitly call `ReadAsync` with caching enabled and check the timestamp.
- `Configs.StreamAsync` delivers revision notifications. A disconnect does not generate a deletion event. After reconnecting, the client compares the incoming revision to the last observed revision. Rolling back a canary can decrease the number. Notifications carry no content. Reading with `ReadAsync` updates the [offline snapshot](client.en.md), while `GetAsync` does not. The application handles content validation, switching versions, retries, and fallback.
- The SDK uses `ResponseHeadersRead` for long-lived responses and applies `HttpClient.Timeout` while establishing the connection. It selects an entry node again and [reconnects after a random wait](#compression-and-reconnecting) if a frame takes more than 18 seconds to arrive, it reaches EOF, the network fails temporarily, or it receives 408, 429, 499, or any 5xx. Every new connection checks `expectedClusterId` when supplied. Access denial, any other 4xx, or a malformed response ends enumeration.
- Both `Services` and `Configs` offer `StreamPatternAsync` to subscribe to many services or configurations by pattern. See the [C# client](client.en.md#subscribe-by-pattern).
- The server keeps only the latest pending view for each connection. It can coalesce changes and does not replay individual historical events on reconnect. Use the audit log and configuration history when you need records of each change.

## Endpoints and permissions

| Operation | Query parameters and response |
| --- | --- |
| `GET /api/v1/services/stream` | Requires `service` or [`pattern`](#subscribe-to-many-services-or-configurations-by-pattern). Accepts `zones`, `availableOnly`, and `incremental`. Supports [gzip](#compression-and-reconnecting). HTTP defaults to all unexpired instances. The `service` event uses the standard discovery response structure plus a `service` field. For `service-changes`, see [Receive only the instances that changed](#receive-only-the-instances-that-changed) |
| `GET /api/v1/configs/stream` | Requires `key` or [`pattern`](#subscribe-to-many-services-or-configurations-by-pattern), and configuration read access. The `config` event has the same shape as one item in a batch watch |
| `POST /api/v1/configs/watch` | The batch watch body also accepts `appId`. Repeated keys in one request share a single directory entry. An immediate comparison with `timeoutMs=0` creates no entry |
| `GET /api/v1/subscriptions` | Administrators inspect current connections by `namespaceId`. Exact filters include `kind=service` or `kind=config`, `group`, `name`, and `appId`. `name` also finds pattern subscriptions that cover it. Configuration watchers include the [revision they received](#see-which-configuration-version-each-client-has). Defaults to page 1 with 50 rows per page, maximum 500 |

Both SSE endpoints accept `namespaceId`, `group`, `appId`, and `clientId`. Configuration subscriptions also accept [canary labels](releases.en.md#target-ips-or-labels) in `labels`. Clients declare the application code and canary identifier. The authenticated username determines the actual access identity. The directory separates connections by target cluster and namespace. Both `connectedAt` and `lastSeen` use the database clock in Unix milliseconds. One-off reads and legacy `SubscribeAsync` service polling create no long-lived session.

## Deployment and troubleshooting

- Allow long responses through reverse proxies and disable caching and buffering. The server sends a `ping` event every 4 to 5 seconds. Allow for database and network jitter when setting idle timeouts. Keep passwords out of query strings.
- Each node runs one change loop per cluster, shared by SSE and configuration long polling. At intervals of up to 400 milliseconds, one query checks every subscribed namespace for new commits. A local commit triggers a check immediately. Without changes, database load does not grow with the number of resources or connections.
- After a commit, Orbit rereads only the subscribed resources in that namespace. It checks for unhealthy and expired instances when their leases run out. An unhealthy instance is reread on every pass until it recovers or expires. Direct database edits leave no audit record. A periodic full check finds them within about 40 seconds. Load tests should vary the write rate within a namespace and the number of subscribed resources in it.
- Subscribers with the same filters share one payload, which is serialized once. Connections that receive complete lists are paced. The interval is the list size times the number of connections on this node that subscribe to the service, at about 100 MiB per second and at most 5 seconds. Changes in between are merged into one push. Small services do not notice the pacing. Use incremental updates for large ones.
- Existing connections usually survive database outages of up to about 2 seconds. During a longer outage, nodes [keep pushing from memory](operations.en.md#keep-working-during-a-database-outage). If a node cannot do that, its connections close and clients reconnect to another node.
- The server rechecks access before pushing data, and connections waiting to push share one account query. For idle connections, it checks account versions in a batch at each heartbeat. On denial, it sends `denied` and closes the stream, or returns HTTP 403 if the response has not started. The directory uses a separate `orbit_streams` table excluded from disaster recovery snapshots. Normal shutdown removes entries. After an abnormal exit, entries expire after 45 seconds and are reclaimed during a later connection or renewal.
- [Multi-node tests](../tests/streams.py) check cross-node visibility, permission revocation, connection cleanup, and batch long polling. [SDK integration tests](../tests/sdk.py) verify automatic failover to a surviving node after an entry node stops.
