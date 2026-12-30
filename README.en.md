<p align="center"><img src="src/Orbit/wwwroot/mark.svg" width="68" alt=""></p>
<h1 align="center">Orbit</h1>
<p align="center"><a href="README.md">简体中文</a> · <strong>English</strong></p>
<p align="center"><strong>Service discovery, dynamic configuration, and release management for .NET applications</strong></p>
<p align="center">
  <a href="https://github.com/smallpeanutbaby/Orbit/actions/workflows/verify.yml"><img alt="Build and tests" src="https://github.com/smallpeanutbaby/Orbit/actions/workflows/verify.yml/badge.svg?branch=main"></a>
</p>
<p align="center">
  <a href="#quick-start">Quick start</a> ·
  <a href="#connect-a-net-application">Connect an app</a> ·
  <a href="docs/console.en.md">Console</a> ·
  <a href="docs/client.en.md">C# SDK</a> ·
  <a href="docs/gateways.en.md">Gateways</a> ·
  <a href="docs/openapi.en.yaml">OpenAPI</a> ·
  <a href="docs/architecture.en.md">Architecture</a> ·
  <a href="docs/comparison.en.md">Feature comparison</a>
</p>

Orbit brings application owners, service instances, configuration, and release history into one console. If your orders service starts failing, you can trace its callers, locate unhealthy instances by availability zone, and check what changed in the last configuration release.

**0.0.1** · C# · ASP.NET Core 10 · Dapper · SQLite / PostgreSQL / MySQL / SQL Server

**NuGet 0.0.1** · [Orbit.Extensions](docs/hosting.en.md) for `IConfiguration`, automatic registration, and calls by service name · [Orbit.Client](docs/client.en.md) for the SDK alone · [Orbit.Yarp or Orbit.Ocelot](docs/gateways.en.md) for gateways · MIT license for all four packages

![Orbit dashboard with available instances by service and zone, server nodes, and recent activity](docs/images/overview.en.png)

<details>
<summary>Explore dark mode, the application catalog, dependencies, and release approvals</summary>

![Dashboard in dark mode](docs/images/dark.en.png)

![Application catalog with search, sorting, and team filters](docs/images/applications.en.png)

![Application details with direct callers, dependencies, and instances](docs/images/topology.en.png)

![Canary review showing the configuration diff and rollout percentage](docs/images/canary.en.png)

[Compact list](docs/images/application-list.en.png) · [Service discovery](docs/images/services.en.png) · [Configuration](docs/images/configs.en.png) · [Release approvals](docs/images/releases.en.png) · [Subscriptions](docs/images/subscriptions.en.png) · [Write consensus](docs/images/consensus.en.png) · [Mobile](docs/images/mobile.en.png)

</details>

## Quick start

Install Git and the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0). The server includes the web console, so you can run Orbit without installing frontend dependencies.

```bash
git clone https://github.com/smallpeanutbaby/Orbit.git
cd Orbit
dotnet restore Orbit.slnx --locked-mode
dotnet run --project src/Orbit -c Release --no-restore
```

Open the [console](http://127.0.0.1:8848) or check [server readiness](http://127.0.0.1:8848/health). Orbit starts with a local SQLite database and an empty `public` namespace. The screenshots use sample data. Select **English** on the sign-in page or in the toolbar. The console remembers your choice when local storage is available.

In a second terminal, run the demo from the repository root. The SDK registers `demo-orders` and renews its lease automatically. The demo registers the address `127.0.0.1:18080` without starting an orders server on that port.

```bash
dotnet run --project examples/DemoClient -c Release --no-restore -- --managed
```

1. Find the `demo-…` name in the terminal output and select it in the console’s **Namespace** menu.
2. Open **Service discovery**, expand `demo-orders`, and turn on **Auto-refresh** to see heartbeats.
3. Press Ctrl+C in the demo terminal to stop the client. It will attempt to deregister the instance.

Orbit manages service registrations and application profiles separately. To record ownership, team, and dependencies, create a profile in **Applications**.

> Local requests have administrator access by default. Before sharing a deployment, [enable authentication](docs/identity.en.md), configure TLS, and consider [encrypting configuration content](docs/releases.en.md). If a reverse proxy provides HTTPS, also [register its address](docs/operations.en.md#access-through-an-https-reverse-proxy). Console sign-in fails without it.

## Connect a .NET application

This ASP.NET Core example loads its configuration from Orbit and registers itself.

1. In the console, create the configuration `orders.json` in the `public` namespace. Choose the `json` format and enter `{ "MaxItems": 20 }`. The configuration is required by default, so the application won’t start without it.
2. Install the package in your .NET 10 web project. Until 0.0.1 is published to nuget.org, first [add the local package source](docs/client.en.md#use-local-packages).

```bash
dotnet add package Orbit.Extensions --version 0.0.1
```

3. Add the connection settings to `appsettings.json`. If the server requires authentication, supply the token through the `OrbitClient__Token` environment variable.

```json
{
  "OrbitClient": {
    "Endpoints": [ "http://127.0.0.1:8848" ],
    "ClusterId": "default",
    "AppId": "orders-api"
  }
}
```

4. Replace `Program.cs` with the following code and run the application.

```csharp
using Microsoft.Extensions.Options;
using Orbit.Extensions;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://*:8080");
builder.AddOrbit()
    .AddConfig("orders.json", section: "Orders")
    .AddRegistration("orders", port: 8080);
builder.Services.Configure<OrderSettings>(builder.Configuration.GetSection("Orders"));

var app = builder.Build();
app.MapGet("/settings", (IOptionsMonitor<OrderSettings> settings) => settings.CurrentValue);
await app.RunAsync();

public sealed class OrderSettings
{
    public int MaxItems { get; set; } = 10;
}
```

Open [/settings](http://127.0.0.1:8080/settings) to see `{"maxItems":20}`, and find `orders` in **Service discovery**. Change `MaxItems` in the console and submit it. Refresh the page to see the new value without restarting the application.

For calls by service name, startup during outages, and multiple registrations, see the [hosting guide](docs/hosting.en.md).

## Features and limits

| Area | What you can do | Limits |
| --- | --- | --- |
| [Applications](docs/applications.en.md) | Track owners, teams, versions, dependencies, services, and configuration | The graph shows only direct dependencies you declare |
| [Service discovery](docs/api.en.md) | Register ephemeral or persistent instances, run health checks, set weights, and filter by zone | Orbit derives services from their instances. The SDK and gateways can choose instances by weight |
| [Configuration releases](docs/releases.en.md) | Check revisions, review diffs, approve canaries, roll back changes, and restore deleted keys | Canary assignment uses the client ID. Each key can have one active candidate |
| [Subscriptions](docs/streams.en.md) | Stream service and configuration updates over SSE, long-poll for configuration, and inspect active subscriptions | Reconnecting restores the current state. Intermediate events may be skipped |
| [Configuration transfers](docs/capacity.en.md) | Clone across namespaces, set quotas, and import or export in bulk | Large imports can be split into files. Each file commits independently |
| [Access control](docs/identity.en.md) | Manage user and service accounts, rotate credentials, grant resource access, and audit changes | Grants apply directly to accounts |

Orbit has its own [HTTP API](docs/api.en.md) and [C# SDK](docs/client.en.md). If you are evaluating a migration, see the [feature comparison with open-source Nacos](docs/comparison.en.md).

## Deployment architecture

```mermaid
flowchart TB
  Apps["Applications · C# SDK / HTTP"] --> A["Orbit node A"]
  Apps --> B["Orbit node B"]
  Console["Web console"] --> A
  A --> SQL[("Primary database · Dapper")]
  B --> SQL
  A -. "Optional writer verification" .-> Quorum["Independent etcd cluster"]
  B -.-> Quorum
  A -. "Scheduled encrypted snapshots" .-> Standby[("Remote standby")]
```

- **Single host.** Start with SQLite. For multiple hosts, choose PostgreSQL, MySQL, or [SQL Server](docs/sqlserver.en.md).
- **Multiple nodes.** Nodes in a cluster share a database and cluster ID. Each node needs a unique node ID. Separate cluster IDs isolate data within the same database. Try the [two-cluster, three-node example](deploy/README.en.md).
- **Recovery.** Optionally use [etcd to verify the active writer](docs/consensus.en.md). Snapshots update the standby asynchronously. Before promoting it, isolate the old primary and [check replication progress](docs/recovery.en.md).

## Development and testing

`Orbit.Domain` defines business rules. `Orbit.Application` coordinates use cases. `Orbit.Infrastructure` handles storage and cluster coordination. `Orbit` hosts the HTTP API and console. Applications can reference `Orbit.Client` independently.

```bash
python3 tests/verify.py
node --test tests/*.test.cjs
```

Tests require Python 3.10+, Node.js 22+, and the .NET 10 SDK. The [test matrix](docs/testing.en.md) covers cross-database migrations, Windows LocalDB, and three-node failover drills.

| Integration | Operations | Maintenance |
| --- | --- | --- |
| [Registration and publishing](docs/quickstart.en.md) | [Server settings](docs/settings.en.md) | [Architecture and request flow](docs/architecture.en.md) |
| [IConfiguration and DI](docs/hosting.en.md) · [C# client](docs/client.en.md) | [Monitoring and alerts](docs/operations.en.md) | [Upgrade checklist](docs/upgrade.en.md) |
| [HTTP examples](docs/api.en.md) · [Error codes](docs/errors.en.md) | [Performance results](docs/performance.en.md) | [Engineering review](docs/review.en.md) · [Contributing](CONTRIBUTING.en.md) |

## License

Orbit is available under the [MIT License](LICENSE).
