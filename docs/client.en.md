# Integrate Orbit with .NET 10

[简体中文](client.md) · **English**

[Home](../README.en.md) · [HTTP API](api.en.md) · [Deployment example](../deploy/README.en.md) · [Client source](../src/Orbit.Client)

[OrbitHub.Client](../src/Orbit.Client/OrbitClient.cs) uses only the HTTP, JSON, and file APIs built into .NET 10. It manages lease renewals and subscriptions. Your application selects traffic destinations, decides how to handle network outages, and manages credentials.

For ASP.NET Core and Worker applications, start with [OrbitHub.Extensions](hosting.en.md). It connects configuration to `IConfiguration` and manages registration with the host. For gateways, choose [OrbitHub.Yarp or OrbitHub.Ocelot](gateways.en.md). Each adapter brings in OrbitHub.Client and subscribes to available endpoints in the background.

## Install

Your application references only `OrbitHub.Client`. Deploy the server separately. Run this command in your .NET 10 application directory.

```bash
dotnet add package OrbitHub.Client --version 0.0.2
```

The package name starts with `OrbitHub`, while code still uses `Orbit`, for example `using Orbit.Client;`. Within the same solution, you can use a project reference instead, as shown in [DemoClient](../examples/DemoClient/DemoClient.csproj). Choose one reference method per application.

### Use local packages

To try changes that are not published yet, build the packages from source. These steps cover all four. First raise `OrbitPackageVersion` in [Directory.Build.props](../Directory.Build.props), so your build is not confused with the same version on nuget.org. Then pack from the repository root.

```bash
dotnet restore Orbit.slnx --locked-mode
dotnet pack Orbit.slnx -c Release --no-restore -o ./artifacts/packages
```

Then add the output directory as a NuGet source. You only need to do this once. Keep the nuget.org source enabled for third-party dependencies.

```bash
dotnet nuget add source /absolute/path/to/Orbit/artifacts/packages --name orbit-local
```

You can then run `dotnet add package` with the new version number. NuGet caches packages by version, so raise the version number each time you pack changed content.

## Register and discover an instance

Open two terminals at the repository root. Start the default standalone server in the first and the [demo](../examples/DemoClient/Program.cs) in the second.

```sh
dotnet restore Orbit.slnx --locked-mode
dotnet run --project src/Orbit
```

```sh
export ORBIT_CLUSTER_ID=default ORBIT_USERNAME=admin
export ORBIT_PASSWORD="$(cat src/Orbit/data/admin-password)"
dotnet run --project examples/DemoClient -- --managed
```

Note the `demo-...` namespace on the first line. Once the demo reports one online instance, select that namespace in the [console](http://127.0.0.1:8848). Enable auto-refresh in the header and check the latest heartbeat for `demo-orders`. It should keep updating. The terminal prints another message only when the list changes. The demo registers `127.0.0.1:18080` without running an application server at that address.

Stop the server. The demo reports a disconnected stream. Keep the same data directory and restart the server after the default 30-second lease has expired. The demo registers again and resubscribes. Press Ctrl+C in the demo terminal, then refresh the console to confirm the instance has disappeared.

| Argument | Behavior |
| --- | --- |
| `--managed` | The SDK manages renewal and recovery. An SSE connection subscribes to the instance list using application code `demo-orders` |
| `--watch` | The demo sends its own heartbeats, publishes `orders.json`, and reports a successful heartbeat with one healthy instance. On exit it removes the configuration only if this run created it and the revision is still unchanged |
| No argument | Manual mode runs one cycle, cleans up, and exits. Use it for a local smoke test |

The commands above use the generated administrator password. To use another account, set `ORBIT_USERNAME` and `ORBIT_PASSWORD` to its username and password. The demo generates a random namespace, so the account needs write access to it. If approvals are mandatory, use `--managed` because manual mode publishes directly and will be rejected. The [two-cluster example](../deploy/README.en.md) uses `ORBIT_CLUSTER_ID=alpha` and `ORBIT_URL=http://127.0.0.1:8848,http://127.0.0.1:8849`.

## Connect from your application

At the repository root, add a reference to your existing .NET 10 project. Substitute the path to your own project.

```sh
dotnet add ./MyApp/MyApp.csproj reference ./src/Orbit.Client/Orbit.Client.csproj
```

The remaining snippets share `http`, `orbit`, and `ct` from this setup. Construct them once at application startup. Stop subscriptions and release leases before disposing of the connection pool.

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

- Supply only trusted HTTP(S) base URLs. Use HTTPS in production, disable automatic redirects, and avoid wrapping writes in external retries. Identity probes send the username and password, so never add an untrusted address.
- With `expectedClusterId` set, the SDK calls `GET /api/v1/identity` on the selected node before each business request and skips addresses in the wrong cluster. If every node has the wrong cluster ID, the SDK throws `InvalidDataException`. If you omit the parameter, the SDK trusts the address list. All backends behind a proxy should point to the same cluster as well.
- Set `appId` to the application code in [Applications](applications.en.md) so administrators can locate the application in the subscription directory. This value plays no part in authorization.
- `clientId` is the stable identifier used for canary assignment. Assign one to each deployment unit. This identifier is independent of the registered instance's port, availability zone, and account. Recreate the client after changing the password.
- `labels` is used by [canaries that target labels](releases.en.md#target-ips-or-labels), for example `new Dictionary<string, string> { ["region"] = "hz" }`. Reads and watches send it automatically.
- `HttpClient.Timeout` applies to a single HTTP round trip. Use a linked cancellation token to limit the duration of an entire operation. Multiple nodes and identity probes can require several round trips. Tune timeouts in relation to heartbeat frequency.

## Manage a service provider's lease

Run the following code once the application port accepts requests. In production, monitor `Completion`. If renewal fails permanently, mark the application as unready and log the error.

```csharp
var key = new InstanceKey("orders", "127.0.0.1", 18080, Zone: "east");
await using var lease = await orbit.Services.MaintainAsync(key, ct: ct);
Console.WriteLine($"Registered {lease.Current.Service}");
await lease.Completion;
```

The [managed registration](../src/Orbit.Client/Services/ServiceRegistration.cs) makes one initial creation attempt. A conflict returns 409. After registration, the SDK renews at the interval recommended by the server. During temporary network failures, or after a 408, 429, 499, or 5xx response, it retries with exponential backoff and jitter, capped at 5 seconds. After such a response, the next attempt uses another node. After recovery it first sends a conditional heartbeat. It recreates the registration only after a 404 indicates a missing lease. Authentication failures, unresolved state conflicts, and protocol errors surface through `Completion` and asynchronous disposal.

**Restarting quickly after a crash.** After an abnormal exit, the old lease remains for up to the server's `ExpireAfterMs`, 30 seconds by default. Registering the same address during that time returns 409. Deployments with a fixed IP and port can set a maximum wait:

```csharp
await using var lease = await orbit.Services.MaintainAsync(key, settings: null,
    takeoverTimeout: TimeSpan.FromSeconds(45), ct);
```

The SDK checks about once per second with a read-only request. It registers again only after the old instance expires or is deregistered, and never overwrites a process that is still renewing. If the address is still occupied when the wait ends, the original 409 is thrown. A persistent instance never expires, so the 409 is thrown immediately. Set the limit above `ExpireAfterMs`. The instance stays out of the service list while waiting.

**Removal right after a crash.** With `RemoveOnDisconnect`, the SDK keeps one extra connection that represents the instance, and the registry removes the instance within seconds after a crash. Available from 0.0.7 with OrbitHub.Client 0.0.3 or later. See the rules and limits in [Remove an instance right after a crash](discovery.en.md#remove-an-instance-right-after-a-crash).

```csharp
await using var lease = await orbit.Services.MaintainAsync(key, new() { RemoveOnDisconnect = true }, ct);
```

`IsConnected` tells whether this connection is open, and `ConnectionError` is the reason for the last failure. A failed connection does not affect renewal. The instance then expires with its lease as usual.

**Changing weights and deregistering instances.** The server assigns an `orbit.registration` ID in ephemeral instance metadata to identify the current registration. This public ID grants no permissions. Leave the reserved key out of your application metadata.

- Changing weight, disabling an instance, or replacing application metadata changes the state tag. After a 409, the new SDK fetches the instance again. It uses the latest `stateTag` for renewal only if the instance key, ephemeral type, and original registration ID still match. Administrator edits persist for the current lease. After expiration the SDK registers again using the original settings.
- Deleting and registering again at the same address creates a different ID. The previous session cannot renew or remove the new registration. Older servers echo the value in the request. When the SDK cannot confirm ownership, it stops renewing.
- Cancelling the token stops background work. Leaving the `await using` scope attempts conditional deregistration with a 5-second timeout. After an abnormal process exit, the server reclaims the instance when its lease expires.

[Upgrade all server nodes](upgrade.en.md) first. Then update the SDK and establish new managed sessions.

If the application already has a scheduler, manage the lease manually with [RegisterAsync, HeartbeatAsync, and UnregisterAsync](../examples/DemoClient/DemoRegistration.cs). Use `new InstanceSettings(Ephemeral: false)` to create a persistent instance. Update its health and deregister it explicitly.

## Subscribe to instances as a consumer

```csharp
try
{
    await foreach (var result in orbit.Services.StreamAsync("orders", zones: ["east"], ct: ct))
    {
        if (result.IsStale)
        {
            Console.WriteLine("Discovery is unavailable. Pausing new traffic.");
            continue;
        }
        Console.WriteLine($"Available instances: {result.Value.Count}");
        // Replace the routing table atomically here. An empty list means no instances are available.
    }
}
catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
```

`StreamAsync` opens an [SSE connection](streams.en.md) and returns the current snapshot. Later updates cover additions, removals, settings, health, and online status. Routine heartbeats produce no duplicate notifications. If your environment cannot forward SSE, use `SubscribeAsync` polling. Its default interval is 2 seconds and its minimum is 100 milliseconds. Each poll is a separate query, so polling clients do not appear in the live connection directory. Both retry on another node after network failures, 408, 429, 499, and 5xx responses, and deliver one result with `IsStale=true` in the meantime. Permission failures still throw and end the subscription.

By default, the SDK returns only healthy, enabled instances with positive weights. While the [protection threshold](api.en.md#protection-threshold) of a service is in effect, it also returns unhealthy ones. Set `availableOnly: false` to see all unexpired instances. On stream disconnection, it delivers an empty list with `IsStale=true` and a capture time of `DateTimeOffset.MinValue`. Reconnecting restores the live list. Use `DiscoverAsync` for a strict one-off read or `ReadAsync` if you allow fallback.

### Subscribe by pattern

To follow many services and discover new ones automatically, use `StreamPatternAsync`. `*` matches any number of characters.

```csharp
await foreach (var result in orbit.Services.StreamPatternAsync("order-*", ct: ct))
{
    if (result.IsStale) continue;
    foreach (var (service, instances) in result.Value)
        Console.WriteLine($"{service}: {instances.Count} available");
}
```

Each result contains every matching service, keyed by service name. Services without changes keep the same list object, so a reference comparison finds the ones that changed. A disconnect delivers one empty dictionary with `IsStale=true`.

For configuration, use `orbit.Configs.StreamPatternAsync`. Each result is a batch of changes. The first batch lists every existing configuration. Each later creation, change or deletion is reported once.

```csharp
await foreach (var changes in orbit.Configs.StreamPatternAsync("app-*.json", ct: ct))
    foreach (var change in changes)
        Console.WriteLine(change.Deleted ? $"{change.Key} deleted" : $"{change.Key} is at revision {change.Revision}");
```

Both return only what the account can read, do not use offline snapshots, and need OrbitHub.Client 0.0.2 and server 0.0.6, or later versions. For event formats and permissions, see [Subscribe to many services or configurations by pattern](streams.en.md#subscribe-to-many-services-or-configurations-by-pattern).

### Manage instances in bulk and change service settings

Administration tools can handle up to 100 instances in one namespace at a time. If one fails, none of the changes take effect. Applications that must stay registered should still use the managed lease described above.

```csharp
var first = new InstanceKey("orders", "10.0.0.1", 8080);
var second = new InstanceKey("orders", "10.0.0.2", 8080);
await orbit.Services.RegisterAllAsync(
    [new(first, new() { Ephemeral = false }), new(second, new() { Ephemeral = false })], ct);
await orbit.Services.UpdateAllAsync([new(first, new() { Weight = 5 }), new(second, new() { Enabled = false })], ct);
await orbit.Services.SaveSettingsAsync(new("orders", ProtectThreshold: 0.6, Description: "Order service"), ct);
await orbit.Services.UnregisterAllAsync([new(first), new(second)], ct);
```

An application registers again with its own settings after a restart, which undoes changes made with `UpdateAllAsync`. To keep a change, save it as an [operator setting](api.en.md#operator-settings). It stays in effect until you remove it:

```csharp
var host = new InstanceKey("orders", "10.0.0.1", 8080);
await orbit.Services.OverrideAllAsync([new(host, new() { Weight = 0 })], ct);
foreach (var item in await orbit.Services.ListOverridesAsync(service: "orders", ct: ct))
    Console.WriteLine($"{item.Ip}:{item.Port} weight {item.Weight}, application weight {item.Own?.Weight}");
await orbit.Services.RestoreAllAsync([new(host)], ct);
```

### Choose one instance by weight

```csharp
using var selector = new ServiceSelector(orbit, new OrbitServiceTarget("orders", zones: ["east"]));
var endpoint = await selector.SelectAsync(ct);
Console.WriteLine($"连接 {endpoint.Address}");
```

[ServiceSelector](../src/Orbit.Client/Services/ServiceSelector.cs) opens one subscription on first use and then reads from memory, so all requests can share it. If a connection fails, call `ReportFailure(endpoint)` to prefer other instances for the next 10 seconds by default. Unlike `StreamAsync` above, it keeps the last received list while disconnected and clears it only when read access is revoked. If no instance is available, it throws `HttpRequestException`.

Applications that use `HttpClient` do not need to select instances themselves. See [Call other services by name](hosting.en.md).

### Empty-list protection

A network partition or a mistake can make every instance of a service disappear from the registry while the applications are still running. With empty-list protection on, a subscription keeps the last list when it suddenly becomes empty, and updates as soon as a new instance appears.

```csharp
var orbit = new OrbitClient(http, endpoints, username, password) { EmptyProtection = true };
```

- It applies to `StreamAsync`, `SubscribeAsync`, `StreamPatternAsync`, `ServiceSelector`, the `HttpClient` integration, and both gateway packages. When subscribing by pattern, each service is protected separately.
- While an old list is kept, `IsProtected` is `true` on the subscription result. The gateways log one warning.
- `DiscoverAsync` still returns the real result of the registry. The list is cleared as usual when the account loses read access.
- The client cannot tell a failure from an intentional shutdown. **After a whole service is really taken offline, running callers keep using the old addresses until they restart.** Protection is therefore off by default.

This needs OrbitHub.Client 0.0.3 or later. With `AddOrbit`, set `"OrbitClient": { "EmptyProtection": true }` in the configuration.

### Set addresses and configuration by hand

When Orbit is completely unavailable, the [local override file](override.en.md) makes running applications use the addresses and configuration you give them.

```csharp
using Orbit.Client.Overrides;

var file = new OverrideFile("/etc/orders/orbit-override.json")
{
    Changed = state => logger.LogWarning(state.Error, "Local override file: {State}", state)
};
var orbit = new OrbitClient(http, endpoints, username, password) { Overrides = file };
```

With `AddOrbit`, set `OrbitClient:OverrideFile` and the log entries are written for you.

## Read configuration, target canaries, and protect revisions

Run the demo in manual mode with `--watch` first and keep it running. Replace the sample namespace below with the one it prints. A 2-second long poll leaves room within the 4-second HTTP timeout.

```csharp
var config = new ConfigKey("orders.json", "demo-0123456789ab");
try
{
    var current = await orbit.Configs.GetAsync(config, ct);
    Console.WriteLine($"Read revision {current.Revision}");
    var updates = await orbit.Configs.WatchAsync([new(config, current.Revision)], 2000, ct);
    if (updates.Count != 0 && !updates[0].Deleted)
    {
        var next = await orbit.Configs.GetAsync(config, ct);
        Console.WriteLine($"New revision {next.Revision}");
    }
    else if (updates.Count != 0) Console.WriteLine("Configuration deleted.");
}
catch (OrbitException ex) when (ex.Code == OrbitErrorCodes.ConfigNotFound)
{
    Console.WriteLine("Configuration missing. Check the namespace or wait for creation.");
}
```

- `GetAsync` and `WatchAsync` automatically use the same `clientId`. Omit it for stable versions. Revision numbers can decrease after canary promotion or cancellation. Compare only for equality. A watch timeout returns an empty collection. Deletion resets the corresponding cursor to 0. Advance the cursor only after successfully applying the new configuration.
- When direct publication is allowed, use `PutAsync(key, content, "json", expectedRevision: 0)` to create a key only if absent. Supply the stable revision when updating or deleting. After a conflict, read the current value and compare changes to avoid overwriting someone else's work. Get history through `HistoryAsync`. See the [HTTP guide](api.en.md) for approvals, import, and export.
- GET requests and heartbeats switch nodes on connection errors, DNS errors, interrupted transfers, timeouts, and HTTP 502, 503, or 504. Each pass tries each distinct address once. Subsequent calls prefer the last successful node. If a node [answers from its in-memory copy](operations.en.md#keep-working-during-a-database-outage), the SDK asks the other nodes first. If they all have only copies, it returns the newest one with its time in `CapturedAt`. The SDK never automatically replays writes or a single watch request once sent. If the write outcome is uncertain, query the actual state first.
- An unsuccessful response throws [OrbitException](../src/Orbit.Client/OrbitException.cs). Use `Code` to identify the cause, for example `OrbitErrorCodes.ConfigChanged`. See [error codes](errors.en.md) for all values. Errors from older servers and proxies have no `Code`, so fall back to `StatusCode`. The exception message contains only the status and error code and is safe to log. Keep passwords, content, and `Detail` out of logs.

Configuration reads and service queries can be served from [node memory](architecture.en.md#reads-from-node-memory), with content at most 1 second old. An `OrbitClient` that has just written or been notified always reads the new content. Content that another application has just published can take up to 1 second to appear if no notification has arrived.

## Search, delete in bulk, and describe configuration

The example finds configurations whose content still mentions an old database address, prints where, and deletes a batch that is no longer used. Deletion supplies the revisions returned by the search. If anyone changes one of them in the meantime, the call returns 409 and keeps everything.

```csharp
var found = await client.Configs.SearchAsync(new("dev", Content: "db-old.internal"), ct);
foreach (var item in found.Items)
    Console.WriteLine($"{item.Group}/{item.Key} line {item.Match?.Line}");

var unused = found.Items.Where(item => item.Key.StartsWith("legacy-"))
    .Select(item => new ConfigCursor(new(item.Key, item.NamespaceId, item.Group), item.Revision)).ToArray();
if (unused.Length > 0) await client.Configs.DeleteAllAsync(unused, ct);

await client.Configs.DescribeAsync(new("orders.json", "dev", "shop"), "Order timeouts and retries, owned by the orders team", ct);
```

One call deletes at most 100 configurations from one namespace. See [Search by content](api.en.md#search-by-content) for the matching rules.

## Clone configurations, manage quotas, and inspect subscriptions

The following example uses an administrator account and assumes `shop/orders.json` exists in namespace `dev`. Cloning checks the stable revision, so read the source using a client without a `clientId` to avoid retrieving a canary candidate. An ordinary account with source read access and target write access can clone configurations too.

```csharp
var management = new OrbitClient(http, nodes, username, password, expectedClusterId: cluster);
var sourceKey = new ConfigKey("orders.json", "dev", "shop");
var targetKey = sourceKey with { NamespaceId = "staging" };
var sourceVersion = await management.Configs.GetAsync(sourceKey, ct);
var copy = await management.Configs.CloneAsync(sourceKey, sourceVersion.Revision, targetKey, ct: ct);
Console.WriteLine(copy.ApprovalId > 0
    ? $"Pending approval for request {copy.ApprovalId}"
    : $"Published target revision {copy.Revision}");

var usage = await management.Configs.GetQuotaAsync("staging", ct);
Console.WriteLine($"{usage.UsedKeys} configurations using {usage.UsedBytes} bytes of content");
var connections = await management.Subscriptions.ListAsync("staging",
    kind: "config", group: "shop", name: "orders.json", appId: "shop-web", ct: ct);
Console.WriteLine($"Matching live subscriptions: {connections.Total}");
// From 0.0.7, see which revision each client received. behind means it has not received the latest content.
foreach (var item in connections.Versions ?? [])
    Console.WriteLine($"Revision {item.Revision}, {item.Clients} clients, {item.State}");
```

- `CloneAsync` allows only new keys by default. To overwrite an existing configuration, set `expectedRevision` to the current target revision. If the source has changed, the target conflicts, or capacity is insufficient, read the latest state before resolving HTTP 409.
- Changing quotas requires administrator access. For example, `await management.Configs.SetQuotaAsync("staging", 100, 1_048_576, ct)` limits the namespace to 100 keys and 1 MiB of UTF-8 content. Set either limit to zero to remove that restriction.
- Only administrators can query the [subscription directory](streams.en.md). Use `kind: "service"` for service subscriptions. Omitted filters are unrestricted. Pagination defaults to page 1 and 50 entries per page. The maximum `pageSize` is 500. The caller's own `appId` does not implicitly filter results.

## Optional offline snapshots

The SDK writes no snapshots to disk by default. Enable them only when the application can accept stale data. Supply a fixed, random 32-byte key through the deployment environment. The example reads a Base64 environment variable. Keep the key separate from the snapshot directory.

```csharp
var secret = Convert.FromBase64String(Environment.GetEnvironmentVariable("ORBIT_SNAPSHOT_KEY")
    ?? throw new InvalidOperationException("Snapshot key is missing"));
var policy = new SnapshotOptions("./private/orbit", secret, TimeSpan.FromSeconds(30));
var offline = new OrbitClient(http, nodes, username, password, expectedClusterId: cluster, snapshots: policy);
var hosts = await offline.Services.ReadAsync("orders", ct: ct);
Console.WriteLine($"Stale: {hosts.IsStale}, captured at {hosts.CapturedAt:O}");
```

`Services.ReadAsync`, `Services.SubscribeAsync`, and `Configs.ReadAsync` first query the server. After a successful read, the SDK encrypts the snapshot with AES-GCM and replaces the file atomically. Snapshots are isolated by cluster, password, and query criteria, including the configuration canary identifier. You can reuse the same directory and key after an application restart.

When `Configs.StreamAsync` or `WatchAsync` reports the same revision as the local snapshot, the snapshot stays. When the revision has changed or the configuration was deleted, the snapshot is discarded at once and rebuilt by the next successful `ReadAsync`. The expiry counts from the last successful read, and notifications do not extend it. For a configuration that rarely changes, set the expiry to the longest age your application can accept, or call `ReadAsync` periodically.

Restrict directory access to the application account. New files on Unix have mode 0600. The SDK must be able to create the directory when initializing snapshots. If a write or cleanup fails at runtime, the current client disables cache fallback. Completed live requests still succeed. Once the directory is available again, remove the old snapshots and reconstruct the client.

Only temporary network failures allow a stale read. Always check `IsStale` and `CapturedAt`. If the snapshot has expired, the clock has moved behind the capture time, the file is corrupt, or the key has changed, the SDK rejects the snapshot. A one-off read then throws the original network exception. HTTP 401, 403, and 404 bypass fallback and invalidate the local copy for that query. Offline clients cannot detect new permission revocations or configuration deletions. Use strict online reads for sensitive data. Clean up files left after expiration or rotation according to the application's retention policy.

## Verification

Run the following commands from the repository root. The [unit tests](../tests/Orbit.UnitTests/Client) require no server. Both process tests run on Linux or macOS with Python 3.10+ and create temporary SQLite databases by default.

```sh
dotnet build Orbit.slnx -c Release
dotnet test tests/Orbit.UnitTests -c Release --no-build --filter "FullyQualifiedName~Orbit.UnitTests.Client"
python3 -B tests/failover.py
python3 -B tests/sdk.py
```

[Failover tests](../tests/failover.py) cover startup and runtime switching. [Managed registration tests](../tests/sdk.py) add addresses from the wrong cluster, take the target server offline for longer than a lease, and verify registration recovery, subsequent renewal, and cleanup on exit.
