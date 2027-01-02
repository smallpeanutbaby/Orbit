# Use Orbit with IConfiguration and dependency injection

[简体中文](hosting.md) · **English**

[Home](../README.en.md) · [C# client](client.en.md) · [Configuration releases](releases.en.md) · [Example source](../examples/OrdersApi/Program.cs)

Use `OrbitHub.Extensions` in ASP.NET Core and Worker applications. It merges Orbit configuration into `IConfiguration`, so `IOptionsMonitor` picks up new releases automatically. It also registers and deregisters the application instance with the host, and lets `HttpClient` call other services by name. If you need only the SDK, keep using [OrbitHub.Client](client.en.md), which has no dependencies.

## Install

Install the package in your .NET 10 project.

```bash
dotnet add package OrbitHub.Extensions --version 0.0.2
```

## Minimal setup

Put the connection settings in `appsettings.json`. Supply the application's username and password through the `OrbitClient__Username` and `OrbitClient__Password` environment variables. [Create the account](identity.en.md) in the console under **Accounts & access**.

```json
{
  "OrbitClient": {
    "Endpoints": [ "http://127.0.0.1:8848" ],
    "ClusterId": "default",
    "NamespaceId": "public",
    "AppId": "orders-api"
  }
}
```

```csharp
using Orbit.Extensions;

var builder = WebApplication.CreateBuilder(args);
builder.AddOrbit()
    .AddConfig("orders.json", section: "Orders")
    .AddRegistration("orders", port: 8080);
builder.Services.Configure<OrderSettings>(builder.Configuration.GetSection("Orders"));
```

`AddOrbit` also registers a singleton `OrbitClient`. Inject it into your own code or use it with [OrbitHub.Yarp and OrbitHub.Ocelot](gateways.en.md). Call `AddOrbit` once per host.

## Connection settings

| Name | Default | Description |
| --- | --- | --- |
| `Endpoints` | None, required | One or more root addresses in the same cluster |
| `Username`, `Password` | Empty | The application's service account. Set both. Supply the password through an environment variable or a secret store |
| `ClusterId` | Empty | Expected cluster ID. Set it in production |
| `NamespaceId`, `Group` | `public`, `DEFAULT_GROUP` | Default scope for configuration and registration. Namespaces usually separate environments |
| `ClientId` | Empty | Stable ID for [canary assignment](releases.en.md). Without it and `Labels`, the application reads only stable releases |
| `Labels` | Empty | [Canary labels](releases.en.md#target-ips-or-labels), for example `"Labels": { "region": "hz" }`. As an environment variable, use `OrbitClient__Labels__region=hz` |
| `AppId` | Empty | Application catalog code shown in the subscription directory |
| `Timeout` | 5 seconds | Limit for one HTTP round trip |
| `EmptyProtection` | `false` | [Empty-list protection](client.en.md#empty-list-protection). Keep the last instance list when a subscribed list suddenly becomes empty, until a new instance appears |
| `OverrideFile` | Empty | Path of the [local override file](override.en.md). When Orbit is unavailable, write addresses and configuration to the file and turn on its switch. The application uses them without a restart |

`AddOrbit(options => ...)` runs after the configuration section is applied and can override these values. `Snapshots` and the `Handler` used for custom certificates can be set only in code.

## How configuration is applied

- **Precedence.** Later sources override earlier ones. By default, Orbit therefore overrides `appsettings.json`, environment variables, and the command line. To give environment variables priority, call `builder.Configuration.AddEnvironmentVariables()` again after `AddConfig`.
- **Reading current values.** Use `IOptionsMonitor<T>`, or `IOptionsSnapshot<T>` within a request. `IOptions<T>` does not change after its first read.
- **Formats.** Content is parsed using the format selected at release time. The key's file extension has no effect.

| Release format | How it is expanded |
| --- | --- |
| `json`, `xml` | Same rules as the built-in .NET configuration sources |
| `yaml` | A single document with a mapping at the root and scalar keys. `<<` merge keys are supported. Aliases must refer to anchors defined earlier |
| `properties` | Dots become levels, so `Db.Host` is read as `Db:Host`. Write `\.` to keep a dot in a key |
| `text`, `html` | The entire content is one value, read by the configuration key's name |

| Situation | Required (default) | `optional: true` |
| --- | --- | --- |
| Missing at startup | Startup fails | Other sources apply. The configuration takes effect once created |
| Orbit unavailable at startup | Uses a local snapshot if available. Otherwise startup fails | Uses a local snapshot if available. Otherwise other sources apply until Orbit recovers |
| Access denied or content cannot be expanded at startup | Startup fails | Startup fails |
| Disconnected while running | Keeps current values and reconnects | Keeps current values and reconnects |
| Content that cannot be expanded is released while running | Keeps current values and logs an error | Keeps current values and logs an error |
| Values that do not fit the application's options are released while running | Keeps current values and logs an error | Keeps current values and logs an error |
| Deleted while running | Keeps current values and logs a warning. The next startup fails | Removes the keys and falls back to other sources |

Before a new revision takes effect, it is tried against the options that follow configuration changes, meaning types bound with `services.Configure<T>(section)` or `BindConfiguration`. If an option can no longer be created, for example because a number is now text or `Validate` fails, the whole revision is ignored. The log lists the option types and the changed keys. If an option depends on two configurations, the first to arrive may be rejected. It is retried automatically once the other takes effect.

- The server does not know your application's types, so the release itself still succeeds. Check it in a test environment or with a [canary release](releases.en.md) first.
- A newly started application reads the bad value. Add `ValidateOnStart()` so that it fails at startup rather than while handling requests.
- Values read directly through `configuration["key"]` or `GetValue` are not checked.

Each configuration uses one SSE connection. Logs include the configuration key, revision, and error type, but never the content.

## Start while Orbit is unavailable

Nothing is written to disk by default. If your application can accept older configuration, enable [encrypted snapshots](client.en.md) and set `ClusterId`.

```csharp
builder.AddOrbit(options => options.Snapshots = new SnapshotOptions(
    "./private/orbit",
    Convert.FromBase64String(builder.Configuration["ORBIT_SNAPSHOT_KEY"]!),
    TimeSpan.FromDays(1)));
```

## Instance registration

- Registration starts after every hosted service has started, when Kestrel is already listening. On a normal shutdown, the instance is deregistered before the port closes. After a crash, the server removes it when the lease expires.
- Registration runs in the background. If Orbit is unavailable, the application still starts and retries every 5 seconds after a failure. After a crash, a restart at the same address waits for the old lease to expire before registering, about 30 seconds at most by default. It never replaces a process that is still renewing its lease.
- With `settings: new() { RemoveOnDisconnect = true }`, the registry [removes the instance within seconds](discovery.en.md#remove-an-instance-right-after-a-crash) after a crash, and a restart at the same address does not have to wait.
- If you omit `ip`, the instance uses the outbound address of its connection to Orbit. This suits container networks and Kubernetes pods. Behind NAT or port mapping, specify an `ip` and `port` that other services can reach.
- You can call `AddRegistration` more than once per process, for example to publish separate HTTP and gRPC ports.

## Call other services by name

```csharp
builder.AddOrbit();
builder.Services.AddHttpClient("inventory").AddOrbitDiscovery("inventory");

app.MapGet("/stock", (IHttpClientFactory clients, CancellationToken ct) =>
    clients.CreateClient("inventory").GetStringAsync("/stock", ct));
```

Typed clients work too, for example `AddHttpClient<InventoryClient>().AddOrbitDiscovery("inventory")`. If no `BaseAddress` is set, the client uses `http://<service name>/`.

- **Instance selection.** Each request goes to a healthy, enabled instance chosen by its weight in Orbit. Weight changes apply immediately. All clients for the same service share one subscription. Use `group`, `namespaceId`, and `zones` to narrow the scope.
- **Instance failures.** If a connection cannot be established, the request moves to another instance, trying up to three, and the failed instance is avoided for 10 seconds. The request has not been sent at that point, so POST is safe to retry too. Errors after the connection is established go straight to the caller. `ConnectTimeout` defaults to 3 seconds if you have not set it.
- **Orbit unavailable.** The last received list stays in use, so calls between services continue. For 30 seconds after reconnecting, existing instances that have not registered again are also kept. The list is cleared immediately if read access is revoked. With [encrypted snapshots](#start-while-orbit-is-unavailable) enabled, a restarted application can also find the previous instances.
- **No available instances.** The call throws `HttpRequestException`, which your existing retry or fallback policy can handle.
- **HTTPS.** Use `https://<service name>/`. The certificate must be valid for the service name. If it uses another domain, set that domain in `DefaultRequestHeaders.Host`.
- **Other addresses.** Only requests whose host matches the service name are rewritten. All others are sent as they are. The service name must be usable as a host name.

For custom protocols and long-lived connections, choose addresses with [ServiceSelector](client.en.md) directly.

## Without the generic host

A console program can add an existing client directly to `ConfigurationBuilder`. The caller disposes of the client's `HttpClient`.

```csharp
using var configuration = (ConfigurationRoot)new ConfigurationBuilder()
    .AddJsonFile("appsettings.json", optional: true)
    .AddOrbit(orbit, new ConfigKey("orders.json"), section: "Orders")
    .Build();
```

## Verify

```bash
dotnet build Orbit.slnx -c Release
dotnet test tests/Orbit.UnitTests -c Release --no-build --filter "FullyQualifiedName~Orbit.UnitTests.Extensions"
python3 -B tests/hosting.py
```

The [unit tests](../tests/Orbit.UnitTests/Extensions) cover formats, snapshots, and failure handling. The [process test](../tests/hosting.py) starts a real server and the [example application](../examples/OrdersApi) to check live updates, deletion, recovery, and deregistration on exit.
