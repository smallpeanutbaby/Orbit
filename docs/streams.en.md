# Live subscriptions and watches

[简体中文](streams.md) · **English**

[Console](console.en.md) · [Applications](applications.en.md) · [C# client](client.en.md) · [HTTP contract](openapi.en.yaml)

Use Server-Sent Events (SSE) to track available endpoints for one service or the current revision of one configuration. The server sends the current view immediately when a connection opens. It sends a new complete view only when the state changes. To watch several configuration keys at once, use the batch long-polling endpoint.

![Subscriptions filtered by service to show connected clients](images/subscriptions.en.png)

## Observe a change locally

Start Orbit locally as described on the [home page](../README.en.md). Run the following command in a terminal. The `-N` option disables curl's output buffering. With authentication enabled, include a Bearer token with the required read or write permissions. Querying the subscription directory also requires administrator access.

```bash
curl -fsSN 'http://127.0.0.1:8848/api/v1/configs/stream?key=checkout&appId=shop-web&clientId=web-01'
```

If the configuration is missing, the first frame contains `revision` 0 and `deleted` true. Leave the terminal open. In a second terminal, inspect the subscription directory and create the configuration.

```bash
api=http://127.0.0.1:8848/api/v1
curl -fsS "$api/subscriptions?kind=config&appId=shop-web"
curl -fsS -X PUT "$api/configs" -H 'Content-Type: application/json' \
  -d '{"key":"checkout","expectedRevision":0,"content":"enabled"}'
```

The first terminal receives `event: config` with `namespaceId`, `group`, `key`, `revision`, and `deleted`. Fetch the content separately using the same `clientId` to ensure the same canary assignment. Press Ctrl+C to stop the watch and check the directory again. The subscription disappears. Delete the test configuration in the console when you finish.

Open another terminal to watch a service. Register, enable, disable, or deregister an `orders` instance in Orbit, then compare `items` in the first frame and subsequent updates.

```bash
curl -fsSN 'http://127.0.0.1:8848/api/v1/services/stream?service=orders&appId=shop-web&availableOnly=true'
```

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

- `Services.StreamAsync` defaults to `availableOnly=true`. It delivers only healthy, enabled instances with positive weights. On disconnection, it emits one empty list with `IsStale=true`. After reconnecting, it emits the current routing table. If your application allows stale data during an outage, explicitly call `ReadAsync` with caching enabled and check the timestamp.
- `Configs.StreamAsync` delivers revision notifications. A disconnect does not generate a deletion event. After reconnecting, the client compares the incoming revision to the last observed revision. Rolling back a canary can decrease the number. Notifications carry no content. Reading with `ReadAsync` updates the [offline snapshot](client.en.md), while `GetAsync` does not. The application handles content validation, switching versions, retries, and fallback.
- The SDK uses `ResponseHeadersRead` for long-lived responses and applies `HttpClient.Timeout` while establishing the connection. It selects an entry node again and reconnects with jittered backoff if a frame takes more than 18 seconds to arrive, it reaches EOF, the network fails temporarily, or it receives 408, 429, 499, or any 5xx. Every new connection checks `expectedClusterId` when supplied. Access denial, any other 4xx, or a malformed response ends enumeration.
- The server keeps only the latest pending view for each connection. It can coalesce changes and does not replay individual historical events on reconnect. Use the audit log and configuration history when you need records of each change.

## Endpoints and permissions

| Operation | Query parameters and response |
| --- | --- |
| `GET /api/v1/services/stream` | Requires `service`. Accepts `zones` and `availableOnly`. HTTP defaults to all unexpired instances. The `service` event uses the standard discovery response structure |
| `GET /api/v1/configs/stream` | Requires `key` and configuration read access. The `config` event has the same shape as one item in a batch watch |
| `POST /api/v1/configs/watch` | The batch watch body also accepts `appId`. Repeated keys in one request share a single directory entry. An immediate comparison with `timeoutMs=0` creates no entry |
| `GET /api/v1/subscriptions` | Administrators inspect current connections by `namespaceId`. Exact filters include `kind=service` or `kind=config`, `group`, `name`, and `appId`. Defaults to page 1 with 50 rows per page, maximum 500 |

Both SSE endpoints accept `namespaceId`, `group`, `appId`, and `clientId`. Clients declare the application code and canary identifier. The authenticated username determines the actual access identity. The directory separates connections by target cluster and namespace. Both `connectedAt` and `lastSeen` use the database clock in Unix milliseconds. One-off reads and legacy `SubscribeAsync` service polling create no long-lived session.

## Deployment and troubleshooting

- Allow long responses through reverse proxies and disable caching and buffering. The server sends a `ping` event every 4 to 5 seconds. Allow for database and network jitter when setting idle timeouts. Keep access tokens out of query strings.
- Each node runs one change loop per cluster, shared by SSE and configuration long polling. At intervals of up to 400 milliseconds, one query checks every subscribed namespace for new commits. A local commit triggers a check immediately. Without changes, database load does not grow with the number of resources or connections.
- After a commit, Orbit rereads only the subscribed resources in that namespace. It checks for unhealthy and expired instances when their leases run out. An unhealthy instance is reread on every pass until it recovers or expires. Direct database edits leave no audit record. A periodic full check finds them within about 40 seconds. Load tests should vary the write rate within a namespace and the number of subscribed resources in it.
- Existing connections usually survive database outages of up to about 2 seconds. If the database stays unavailable, connections close and clients reconnect to another node.
- The server rechecks access before pushing data. For idle connections, it checks account versions in a batch at each heartbeat. On denial, it sends `denied` and closes the stream, or returns HTTP 403 if the response has not started. The directory uses a separate `orbit_streams` table excluded from disaster recovery snapshots. Normal shutdown removes entries. After an abnormal exit, entries expire after 45 seconds and are reclaimed during a later connection or renewal.
- [Multi-node tests](../tests/streams.py) check cross-node visibility, permission revocation, connection cleanup, and batch long polling. [SDK integration tests](../tests/sdk.py) verify automatic failover to a surviving node after an entry node stops.
