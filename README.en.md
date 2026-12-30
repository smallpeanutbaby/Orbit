<p align="center"><img src="src/Orbit/wwwroot/mark.svg" width="68" alt=""></p>
<h1 align="center">Orbit</h1>
<p align="center"><a href="README.md">简体中文</a> · <strong>English</strong></p>
<p align="center"><strong>Service discovery, dynamic configuration, and release management for .NET applications</strong></p>
<p align="center">
  <a href="https://github.com/smallpeanutbaby/Orbit/actions/workflows/verify.yml"><img alt="Build and tests" src="https://github.com/smallpeanutbaby/Orbit/actions/workflows/verify.yml/badge.svg?branch=main"></a>
</p>
<p align="center">
  <a href="#quick-start">Quick start</a> ·
  <a href="docs/console.md">Console</a> ·
  <a href="docs/client.md">C# SDK</a> ·
  <a href="docs/openapi.yaml">OpenAPI</a> ·
  <a href="docs/architecture.md">Architecture</a> ·
  <a href="docs/comparison.md">Feature comparison</a>
</p>

Orbit brings application owners, service instances, configuration, and release history into one console. If your orders service starts failing, you can trace its callers, locate unhealthy instances by availability zone, and check what changed in the last configuration release.

**0.5.1** · C# · ASP.NET Core 10 · Dapper · SQLite / PostgreSQL / MySQL / SQL Server

![Orbit dashboard with available instances by service and zone, server nodes, and recent activity](docs/images/overview.png)

<details>
<summary>Explore dark mode, the application catalog, dependencies, and release approvals</summary>

![Dashboard in dark mode](docs/images/dark.png)

![Application catalog with search, sorting, and team filters](docs/images/applications.png)

![Application details with direct callers, dependencies, and instances](docs/images/topology.png)

![Canary review showing the configuration diff and rollout percentage](docs/images/canary.png)

[Compact list](docs/images/application-list.png) · [Service discovery](docs/images/services.png) · [Configuration](docs/images/configs.png) · [Release approvals](docs/images/releases.png) · [Subscriptions](docs/images/subscriptions.png) · [Write consensus](docs/images/consensus.png) · [Mobile](docs/images/mobile.png)

</details>

## Quick start

Install Git and the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0). The server includes the web console, so you can run Orbit without installing frontend dependencies.

```bash
git clone https://github.com/smallpeanutbaby/Orbit.git
cd Orbit
dotnet restore Orbit.slnx --locked-mode
dotnet run --project src/Orbit -c Release --no-restore
```

Open the [console](http://127.0.0.1:8848) or check [server readiness](http://127.0.0.1:8848/health). Orbit starts with a local SQLite database and an empty `public` namespace. The screenshots use sample data.

In a second terminal, run the demo from the repository root. The SDK registers `demo-orders` and renews its lease automatically. The demo registers the address `127.0.0.1:18080` without starting an orders server on that port.

```bash
dotnet run --project examples/DemoClient -c Release --no-restore -- --managed
```

1. Find the `demo-…` name in the terminal output and select it in the console’s **Namespace (命名空间)** menu.
2. Open **Service discovery (服务发现)**, expand `demo-orders`, and turn on **Auto-refresh (自动刷新)** to see heartbeats.
3. Press Ctrl+C in the demo terminal to stop the client. It will attempt to deregister the instance.

Orbit manages service registrations and application profiles separately. To record ownership, team, and dependencies, create a profile in **Applications (应用中心)**.

> Local requests have administrator access by default. Before sharing a deployment, [enable authentication](docs/identity.md), configure TLS, and consider [encrypting configuration content](docs/releases.md).

## Features and limits

| Area | What you can do | Limits |
| --- | --- | --- |
| [Applications](docs/applications.md) | Track owners, teams, versions, dependencies, services, and configuration | The graph shows only direct dependencies you declare |
| [Service discovery](docs/api.md) | Register ephemeral or persistent instances, run health checks, set weights, and filter by zone | Orbit derives services from their instances. Clients choose which instance to call |
| [Configuration releases](docs/releases.md) | Check revisions, review diffs, approve canaries, roll back changes, and restore deleted keys | Canary assignment uses the client ID. Each key can have one active candidate |
| [Subscriptions](docs/streams.md) | Stream service and configuration updates over SSE, long-poll for configuration, and inspect active subscriptions | Reconnecting restores the current state. Intermediate events may be skipped |
| [Configuration transfers](docs/capacity.md) | Clone across namespaces, set quotas, and import or export in bulk | Large imports can be split into files. Each file commits independently |
| [Access control](docs/identity.md) | Manage user and service accounts, rotate credentials, grant resource access, and audit changes | Grants apply directly to accounts |

Orbit has its own [HTTP API](docs/api.md) and [C# SDK](docs/client.md). If you are evaluating a migration, see the [feature comparison with open-source Nacos](docs/comparison.md).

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

- **Single host.** Start with SQLite. For multiple hosts, choose PostgreSQL, MySQL, or [SQL Server](docs/sqlserver.md).
- **Multiple nodes.** Nodes in a cluster share a database and cluster ID. Each node needs a unique node ID. Separate cluster IDs isolate data within the same database. Try the [two-cluster, three-node example](deploy/README.md).
- **Recovery.** Optionally use [etcd to verify the active writer](docs/consensus.md). Snapshots update the standby asynchronously. Before promoting it, isolate the old primary and [check replication progress](docs/recovery.md).

## Development and testing

`Orbit.Domain` defines business rules. `Orbit.Application` coordinates use cases. `Orbit.Infrastructure` handles storage and cluster coordination. `Orbit` hosts the HTTP API and console. Applications can reference `Orbit.Client` independently.

```bash
python3 tests/verify.py
node --test tests/*.test.cjs
```

Tests require Python 3.10+, Node.js 22+, and the .NET 10 SDK. The [test matrix](docs/testing.md) covers cross-database migrations, Windows LocalDB, and three-node failover drills.

The console and detailed guides are currently in Simplified Chinese.

| Integration | Operations | Maintenance |
| --- | --- | --- |
| [Registration and publishing](docs/quickstart.md) | [Server settings](docs/settings.md) | [Architecture and request flow](docs/architecture.md) |
| [C# client](docs/client.md) | [Monitoring and alerts](docs/operations.md) | [Upgrade checklist](docs/upgrade.md) |
| [HTTP examples](docs/api.md) | [Performance results](docs/performance.md) | [Engineering review](docs/review.md) · [Contributing](CONTRIBUTING.md) |
