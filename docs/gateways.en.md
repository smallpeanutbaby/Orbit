# Connect YARP or Ocelot to Orbit with NuGet

[简体中文](gateways.md) · **English**

[Home](../README.en.md) · [Client](client.en.md) · [Test matrix](testing.en.md)

The gateway owns routes, authentication, protocols and load balancing. Orbit supplies a live list of available IP addresses and ports for each selected service. Start with YARP if you prefer to define routes in ASP.NET Core using C#. If you already use Ocelot, keep your existing routes and add the Ocelot adapter.

## Choose one package

These packages were tested with .NET 10 and Orbit server 0.0.6. All packages use client version 0.0.2. The server has its own release cycle.

| Application | Direct reference | Dependencies installed by NuGet | Example |
| --- | --- | --- | --- |
| Service or client | `OrbitHub.Client` | No third-party dependencies | [DemoClient](../examples/DemoClient) |
| [Generic host application](hosting.en.md) | `OrbitHub.Extensions` | OrbitHub.Client, Microsoft.Extensions 10.0.16, YamlDotNet 18.1.2 | [OrdersApi](../examples/OrdersApi/Program.cs) |
| YARP gateway | `OrbitHub.Yarp` | OrbitHub.Client, Yarp.ReverseProxy 2.3.0 | [YarpGateway](../examples/YarpGateway/Program.cs) |
| Ocelot gateway | `OrbitHub.Ocelot` | OrbitHub.Client, Ocelot 25.0.3, MVC NewtonsoftJson 10.0.16 | [OcelotGateway](../examples/OcelotGateway/Program.cs) |

Install the package in your ASP.NET Core project. The following example installs YARP. For Ocelot, replace the package name with `OrbitHub.Ocelot`.

```bash
dotnet add package OrbitHub.Yarp --version 0.0.2
```

## Connect to the registry

Both examples use a separate HTTP connection pool for discovery. The host disposes of the pool at shutdown. This minimal setup binds a single service name. Move the `using` directives for your chosen gateway to the top of the file and register its services before `builder.Build()`.

```csharp
using Orbit.Client;
using Orbit.Client.Services;

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;
builder.Services.AddSingleton(_ => new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
{
    Timeout = TimeSpan.FromSeconds(5)
});
builder.Services.AddSingleton(sp => new OrbitClient(sp.GetRequiredService<HttpClient>(),
    [new Uri(config["ORBIT_URL"] ?? "http://127.0.0.1:8848")],
    config["ORBIT_USERNAME"], config["ORBIT_PASSWORD"], expectedClusterId: config["ORBIT_CLUSTER_ID"] ?? "default"));
var target = new OrbitServiceTarget("orders");
```

The examples also read `ORBIT_NAMESPACE`, `ORBIT_GROUP` and `ORBIT_ZONES`. Defaults are `public`, `DEFAULT_GROUP` and all zones. Separate zones with commas, such as `east,west`. Set `ORBIT_URL` to one trusted root address. For multiple endpoints in the same cluster, pass an array as described in the [client guide](client.en.md). Set `ORBIT_USERNAME` and `ORBIT_PASSWORD` to an account with read access to the target service. Proxied requests never carry them.

### YARP

```csharp
using Orbit.Yarp;
using Yarp.ReverseProxy.Configuration;

builder.Services.AddReverseProxy()
    .LoadFromMemory([new RouteConfig
    {
        RouteId = "orders",
        ClusterId = "sales",
        Match = new RouteMatch { Path = "/orders/{**rest}" }
    }], [])
    .AddOrbitCluster("sales", target);

var app = builder.Build();
app.MapReverseProxy();
await app.RunAsync();
```

`sales` is the YARP cluster ID and `orders` is the Orbit service. Bind each cluster only once. To supply proxy policies, pass a `ClusterConfig` and leave `Destinations` empty. For HTTPS backends, specify `scheme: "https"` and ensure the certificate covers the instance address.

### Ocelot

```csharp
using Ocelot.DependencyInjection;
using Ocelot.Middleware;
using Orbit.Ocelot;

builder.Configuration.AddJsonFile("ocelot.json", optional: false, reloadOnChange: false);
builder.Services.AddOcelot(builder.Configuration).AddOrbitDiscovery(target);

var app = builder.Build();
await app.UseOcelot();
await app.RunAsync();
```

Copy [ocelot.json](../examples/OcelotGateway/ocelot.json) to the project root. Set `GlobalConfiguration.ServiceDiscoveryProvider.Type` to `OrbitDiscoveryProvider`. Set the route's `ServiceName` to `orders` and choose the protocol with `DownstreamScheme`. Pass all targets in one call to `AddOrbitDiscovery`. Each service name maps to exactly one scope. Undeclared services receive no traffic.

## Split traffic by weight

By default, weights only exclude instances set to zero, and the gateway's own policy decides the share of traffic. To let the weights in the console decide it, enable the included `OrbitWeighted` policy. Weight changes apply immediately without restarting the gateway.

For YARP, set it on the cluster:

```csharp
builder.Services.AddReverseProxy()
    .LoadFromConfig(builder.Configuration.GetSection("ReverseProxy"))
    .AddOrbitCluster(new ClusterConfig
    {
        ClusterId = "sales",
        LoadBalancingPolicy = OrbitYarpExtensions.WeightedPolicy
    }, target);
```

For Ocelot, set it on the route in `ocelot.json`:

```json
"LoadBalancerOptions": { "Type": "OrbitWeighted" }
```

## Keep routes in Orbit too

Add [OrbitHub.Extensions](hosting.en.md) to release, review, and roll back gateway routes like any other configuration, without restarting the gateway. It also registers `OrbitClient`, so you can drop the manual client setup above.

```csharp
builder.AddOrbit().AddConfig("gateway.json");
```

For YARP, put the `ReverseProxy` section in `gateway.json` and load it with `LoadFromConfig`. For Ocelot, release the full content of `ocelot.json` to Orbit and remove `AddJsonFile`. Services used by routes must still be declared in code with `AddOrbitCluster` or `AddOrbitDiscovery`. Releasing configuration alone cannot send traffic to an undeclared service.

## Verify forwarding and removal locally

Use a fresh local test environment with default settings. Open four terminals in the repository root. The commands below use Bash, Python 3 and curl.

**1. Start the registry.** Keep this terminal running.

```bash
dotnet run --project src/Orbit --no-launch-profile
```

**2. Start the orders backend.** Serve the test file from a temporary directory on loopback.

```bash
demo=$(mktemp -d)
mkdir "$demo/orders"
printf 'orders OK\n' > "$demo/orders/ping"
python3 -m http.server 18080 --bind 127.0.0.1 --directory "$demo"
```

**3. Run one gateway.** Choose one command.

```bash
export ORBIT_USERNAME=admin ORBIT_PASSWORD="$(cat src/Orbit/data/admin-password)"
ASPNETCORE_URLS=http://127.0.0.1:5081 dotnet run --project examples/YarpGateway --no-launch-profile
```

```bash
export ORBIT_USERNAME=admin ORBIT_PASSWORD="$(cat src/Orbit/data/admin-password)"
ASPNETCORE_URLS=http://127.0.0.1:5081 dotnet run --project examples/OcelotGateway --no-launch-profile
```

**4. Register, request and deregister.** The persistent instance needs no heartbeats. Expect `orders OK` after the first subscription update. Run the delete command only if this registration succeeded.

```bash
api=http://127.0.0.1:8848/api/v1/instances
auth="admin:$(cat src/Orbit/data/admin-password)"
url='http://127.0.0.1:5081/orders/ping?foo=bar'
curl -fsS -u "$auth" "$api" -H 'Content-Type: application/json' \
  -d '{"service":"orders","ip":"127.0.0.1","port":18080,"ephemeral":false}'
curl -fsS --retry 10 --retry-all-errors --retry-delay 1 "$url"
```

```bash
curl -fsS -u "$auth" -X DELETE "$api?service=orders&ip=127.0.0.1&port=18080"
curl -i "$url"
```

Updates arrive asynchronously. Retry the last request after deregistration if necessary. With the backend still running, the YARP example returns 503 and the Ocelot example returns 404. If these responses persist after registration, check the service scope, cluster, read permissions and gateway logs.

## Runtime behavior

- [OrbitServiceTarget](../src/Orbit.Client/Services/OrbitServiceTarget.cs) supports a single lookup with `ResolveAsync` or an SSE subscription with `WatchAsync`. Both adapters receive full lists in the background and read the current addresses from memory when forwarding.
- Only healthy, enabled instances with a positive weight qualify. Each IP and port appears once. The `OrbitWeighted` policy splits traffic by weight. With any other policy, positive weights only affect eligibility.
- While disconnected from Orbit, the gateway keeps the last received addresses, so traffic continues. It updates automatically after reconnecting. For the first 30 seconds, existing instances that have not registered again are kept, so an Orbit restart or a database failover does not interrupt traffic.
- When every instance of a service suddenly disappears from the registry, the gateway clears its destinations by default. With [empty-list protection](client.en.md#empty-list-protection), it keeps the last received addresses.
- If Orbit stays down and backends move to new addresses, write those to the [local override file](override.en.md). The gateway picks them up without a restart.
- After an instance crashes, Orbit removes it only when its lease expires. Until then, a request that cannot connect moves to another instance, trying up to three, and the failed instance is avoided for 10 seconds. The request has not been sent at that point, so POST is safe to retry too. Requests already sent when the instance crashes still fail.
- If a machine loses power, connections get no response. Both gateways move on after 3 seconds. If you use `ConfigureHttpClient` or your own `IForwarderHttpClientFactory` with YARP, your settings apply, and the wait is 15 seconds unless you set `ConnectTimeout`. Connections opened before the power loss do not fail at once. They wait for the caller to time out.
- The 10-second exclusion applies to a YARP cluster only if you have not set `HealthCheck.Passive`. Your own setting takes precedence. With session affinity and a `FailurePolicy` of `Return503Error`, requests stay on their instance.
- Destinations are empty before the first snapshot and after read access is revoked. If `OrbitClient` uses [encrypted snapshots](client.en.md), a gateway restarted while Orbit is unavailable can use the previous addresses until the snapshot expires.
- In production, configure separate access controls for the gateway and restrict who can register backend addresses.
