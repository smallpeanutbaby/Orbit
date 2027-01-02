<p align="center"><img src="src/Orbit/wwwroot/mark.svg" width="68" alt=""></p>
<h1 align="center">Orbit</h1>
<p align="center"><a href="README.md">简体中文</a> · <strong>English</strong></p>
<p align="center"><strong>Service discovery, dynamic configuration, and release management for .NET applications</strong></p>
<p align="center">
  <a href="https://github.com/smallpeanutbaby/Orbit/actions/workflows/verify.yml"><img alt="Build and tests" src="https://github.com/smallpeanutbaby/Orbit/actions/workflows/verify.yml/badge.svg?branch=main"></a>
</p>
<p align="center">
  <a href="#quick-start">Quick start</a> ·
  <a href="#choose-a-nuget-package">NuGet packages</a> ·
  <a href="#connect-a-net-application">Connect an app</a> ·
  <a href="#release-a-configuration-change">Release configuration</a> ·
  <a href="#deployment-architecture">Deployment</a> ·
  <a href="#common-questions">Common questions</a> ·
  <a href="#documentation">All guides</a>
</p>

Orbit answers two questions for .NET teams: which instances of a service are available right now, and which version of the configuration is each application using? The server is a single ASP.NET Core process with a built-in web console. Install one NuGet package in an application, and it registers its instances, reads configuration that updates live, and calls other services by name.

Orbit also links each application’s owner, dependencies, instances, configuration, and release history. If your orders service starts failing, you can see which callers are affected in the dependency graph, locate the unhealthy instances by availability zone, and check what changed in the last configuration release.

**Server 0.0.6** · C# · ASP.NET Core 10 · Dapper · SQLite / PostgreSQL / MySQL / SQL Server

**NuGet 0.0.2** · OrbitHub.Extensions · OrbitHub.Client · OrbitHub.Yarp · OrbitHub.Ocelot, all under the MIT license

![Orbit dashboard with available instances by service and zone, server nodes, and recent activity](docs/images/overview.en.png)

<details>
<summary>Explore dark mode, the application catalog, dependencies, and release approvals</summary>

![Dashboard in dark mode](docs/images/dark.en.png)

![Application catalog with search, sorting, and team filters](docs/images/applications.en.png)

![Application details with direct callers, dependencies, and instances](docs/images/topology.en.png)

![Canary review showing the configuration diff and rollout percentage](docs/images/canary.en.png)

[Compact list](docs/images/application-list.en.png) · [Service discovery](docs/images/services.en.png) · [Configuration](docs/images/configs.en.png) · [Release approvals](docs/images/releases.en.png) · [Subscriptions](docs/images/subscriptions.en.png) · [Write consensus](docs/images/consensus.en.png) · [Mobile](docs/images/mobile.en.png)

</details>

## What you can do with it

- **Let services find each other.** An application registers once it is listening and deregisters on a normal exit. After a crash, the server removes the instance when its lease expires. Callers send requests to a service name, get a healthy instance chosen by weight, and move to another if they can’t connect.
- **Update configuration without a restart.** Orbit configuration merges into `IConfiguration`, and `IOptionsMonitor` picks up each new release. JSON, XML, YAML, properties, and plain text are supported.
- **Limit the impact of every change.** Compare the diff before publishing, require approval from another person, and let a share of clients try the new version before you promote or cancel it. You can roll back to earlier versions and restore deleted configuration.
- **Know who owns an application and who depends on it.** The application catalog records owners, teams, and dependencies, and links them to services, configuration, and releases.
- **Keep gateways in step with your instances.** YARP and Ocelot destinations update as instances come and go, with no gateway configuration changes.
- **Grant access by person and resource.** Give each person and service its own account, with read or write access by namespace, group, and resource. Every change is audited.

## Quick start

Install Git and the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0). Orbit uses a local SQLite file by default, so you don’t need a database server or a frontend build.

### 1. Start the server

```bash
git clone https://github.com/smallpeanutbaby/Orbit.git
cd Orbit
dotnet restore Orbit.slnx --locked-mode
dotnet run --project src/Orbit -c Release --no-restore
```

Open the [console](http://127.0.0.1:8848), or check [server readiness](http://127.0.0.1:8848/health). The server is ready when the response contains `"status":"UP"`. The username is `admin`. The password is generated on first start. You can find it in the startup log and in `src/Orbit/data/admin-password`. The console starts in Chinese. Select **English** on the sign-in page or in the toolbar to switch. The screenshots on this page use sample data, so your console will be empty at first.

| Setting on first start | Default | How to change it |
| --- | --- | --- |
| Address | `http://127.0.0.1:8848`, local requests only | `ASPNETCORE_URLS`, `Orbit__AllowRemote` |
| Sign-in | Required for the console and the API. Username `admin`, generated password | `Orbit__AdminToken` |
| Database | SQLite, stored in `src/Orbit/data/orbit.db` | `Orbit__Provider`, `Orbit__DataDirectory` |
| Namespace and group | `public`, `DEFAULT_GROUP` | Create more in the console, or set them in the client |
| Instance lease | Unhealthy after 15 seconds without a heartbeat, removed after 30 | `Orbit__UnhealthyAfterMs`, `Orbit__ExpireAfterMs` |

> These defaults are only suitable for trying Orbit on your own computer. Work through the [pre-production checklist](#before-you-go-live) before you share a deployment.

### 2. Register a sample service

Keep the server running. In a second terminal, run the demo from the repository root. The SDK registers `demo-orders` and renews its lease automatically. The demo registers the address `127.0.0.1:18080` without starting an orders server on that port. Applications also need a username and password. The demo uses the administrator account.

```bash
export ORBIT_USERNAME=admin
export ORBIT_PASSWORD="$(cat src/Orbit/data/admin-password)"
dotnet run --project examples/DemoClient -c Release --no-restore -- --managed
```

1. Find the `demo-…` name in the terminal output and select it in the console’s **Namespace** menu. Each run uses a new namespace, so it doesn’t affect other data.
2. Open **Service discovery**, expand `demo-orders`, and turn on **Auto-refresh** to see heartbeats.
3. Press Ctrl+C in the demo terminal to stop the client. It attempts to deregister the instance, which disappears after a refresh.

To try registration, discovery, publishing, and watching from the command line, continue with the [quickstart guide](docs/quickstart.en.md). Orbit manages service registrations and application profiles separately. To record ownership, team, and dependencies, create a profile in **Applications**.

## Choose a NuGet package

All packages target .NET 10. If you’re not sure which one you need, choose `OrbitHub.Extensions`.

| Your project | Install | What you get | Included dependencies |
| --- | --- | --- | --- |
| ASP.NET Core or worker app | [OrbitHub.Extensions](docs/hosting.en.md) | Configuration in `IConfiguration`, automatic registration, and `HttpClient` calls by service name | OrbitHub.Client, Microsoft.Extensions 10, YamlDotNet |
| Console or desktop app, or one that controls registration and subscriptions itself | [OrbitHub.Client](docs/client.en.md) | The full SDK: registration, renewal, discovery, configuration, subscriptions, and offline snapshots | No third-party dependencies |
| YARP gateway | [OrbitHub.Yarp](docs/gateways.en.md), ideally with OrbitHub.Extensions | Orbit instances as cluster destinations, with optional weighting | OrbitHub.Client, YARP 2.3 |
| Ocelot gateway | [OrbitHub.Ocelot](docs/gateways.en.md), ideally with OrbitHub.Extensions | Orbit instances as downstream addresses, with optional weighting | OrbitHub.Client, Ocelot 25 |

The other three packages build on `OrbitHub.Client` and include it, so you don’t need to install it separately. With `OrbitHub.Extensions` in a gateway project, one call to `builder.AddOrbit()` sets up the connection, and you can publish routes through Orbit too. Java, Go, Python, and Node.js applications have [their own SDKs](docs/sdks.en.md).

The four packages are on nuget.org. They share one version number and are upgraded independently of the server. Package names start with `OrbitHub`, while code still uses `Orbit`, for example `using Orbit.Extensions;`.

## Connect a .NET application

This walkthrough starts with an empty ASP.NET Core project and connects its configuration, registration, and service calls to Orbit. Start the server first, as described in the [quick start](#quick-start).

### 1. Create the configuration

In the console, open **Configuration** in the `public` namespace and create `orders.json`. Choose the `json` format and enter the following content.

```json
{ "MaxItems": 20 }
```

The configuration is required by default. The application won’t start without it, so it can’t go live with the wrong defaults.

### 2. Create a project and install the package

Run these commands outside the Orbit repository, so the new project doesn’t inherit its build settings. For an existing project, you only need the last line.

```bash
dotnet new web -n OrdersApi
cd OrdersApi
dotnet add package OrbitHub.Extensions --version 0.0.2
```

### 3. Add the connection settings

Replace `appsettings.json` with the following content. `Endpoints` is required. If the cluster has several nodes, list them all and the client fails over between them. `ClusterId` must match the server and guards against connecting to the wrong environment. `AppId` is the application’s code in the catalog, which helps you find it in the subscription directory.

```json
{
  "OrbitClient": {
    "Endpoints": [ "http://127.0.0.1:8848" ],
    "ClusterId": "default",
    "AppId": "orders-api"
  }
}
```

Then create an account for the application. In the console, open **Accounts & access → New account**. Enter `orders-api` as the username, choose **Service account**, and add two grants: read the configuration `orders.json`, and read and write the service `orders`. The password is shown once when you save. Pass it to the application through environment variables. Don’t put it in `appsettings.json`.

```bash
export OrbitClient__Username=orders-api
export OrbitClient__Password='<password>'
```

In PowerShell, use the form `$env:OrbitClient__Username = 'orders-api'`.

### 4. Update Program.cs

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

| Call | What it does |
| --- | --- |
| `AddOrbit()` | Reads the `OrbitClient` section and connects. Call it once per application. You can then inject `OrbitClient` to use the SDK directly |
| `AddConfig("orders.json", section: "Orders")` | Puts the content of `orders.json` in the `Orders` section and keeps it up to date |
| `AddRegistration("orders", port: 8080)` | Registers the application as the `orders` service once it is listening, and deregisters it on exit |

### 5. Run it and change the configuration

```bash
dotnet run
```

1. Open [/settings](http://127.0.0.1:8080/settings) to see `{"maxItems":20}`.
2. Open **Service discovery** in the console. The new instance is listed under `orders`.
3. In **Configuration**, change `MaxItems` to `30` and submit it. Refresh `/settings` to see the new value. The application didn’t restart.
4. Press Ctrl+C to stop the application. Its instance disappears from the service list.

### 6. Call other services by name

Add service discovery to an `HttpClient` before `builder.Build()`:

```csharp
builder.Services.AddHttpClient("inventory").AddOrbitDiscovery("inventory");
```

Requests now go to an available `inventory` instance, with no IP address or port in your code. The application’s account needs read access to the service `inventory`.

```csharp
app.MapGet("/stock", (IHttpClientFactory clients, CancellationToken ct) =>
    clients.CreateClient("inventory").GetStringAsync("/stock", ct));
```

Each request picks an instance by the weights set in the console. If a connection can’t be established, the client tries another instance, up to three in total. If no instance is available, it throws `HttpRequestException`.

### What happens when something fails

| Situation | What the application does |
| --- | --- |
| The database behind Orbit is down | Can still read configuration, register, and find services, even after a restart, for up to 30 minutes by default. Publishing and other changes wait for the database. See [working during a database outage](docs/operations.en.md#keep-working-during-a-database-outage) |
| It loses its connection to Orbit | Keeps the current configuration, calls services at the last known addresses, and reconnects in the background |
| Orbit is unavailable at startup | Startup fails if a required configuration can’t be read. With `optional: true`, the application uses other sources until Orbit is back. You can also enable [encrypted snapshots](docs/hosting.en.md#start-while-orbit-is-unavailable) |
| Someone publishes content the application can’t read, such as JSON with an array at the root, or text where a number belongs | Keeps the current values and logs an error. The server rejects content with syntax errors at publication |
| A required configuration is deleted while the application is running | Keeps the current values and logs a warning. The next startup fails |
| It can’t connect to an instance | Tries another one and avoids the failed instance for 10 seconds |
| It crashes before it can deregister | The instance is removed when its lease expires, 30 seconds by default, or within seconds with [removal on disconnect](docs/discovery.en.md#remove-an-instance-right-after-a-crash) |

For formats, precedence, multiple registrations, and typed clients, see the [hosting guide](docs/hosting.en.md).

### Connect a YARP gateway

Install `OrbitHub.Yarp` and `OrbitHub.Extensions` in the gateway project, and add the same `OrbitClient` section to `appsettings.json`. The gateway still defines its routes. Orbit supplies the destinations.

```csharp
using Orbit.Client.Services;
using Orbit.Extensions;
using Orbit.Yarp;

var builder = WebApplication.CreateBuilder(args);
builder.AddOrbit();
builder.Services.AddReverseProxy()
    .LoadFromConfig(builder.Configuration.GetSection("ReverseProxy"))
    .AddOrbitCluster("orders", new OrbitServiceTarget("orders"));

var app = builder.Build();
app.MapReverseProxy();
await app.RunAsync();
```

The first argument of `AddOrbitCluster` is the YARP cluster ID used by your routes. `OrbitServiceTarget` names the service in Orbit. For complete route configuration, weighting, and Ocelot, see the [gateway guide](docs/gateways.en.md).

### Connect applications in other languages

Java, Go, Python, and Node.js have [SDKs with the same features](docs/sdks.en.md): register instances, discover services, and read and watch configuration. In any other language, call the HTTP API. For example, list the available `orders` instances:

```bash
curl -fsS -u "$ORBIT_USERNAME:$ORBIT_PASSWORD" \
  "http://127.0.0.1:8848/api/v1/services/instances?service=orders&availableOnly=true"
```

See the [HTTP API guide](docs/api.en.md) for registration, heartbeat, configuration, and subscription requests, and the [OpenAPI document](docs/openapi.en.yaml) for the full definition.

## Release a configuration change

Every edit carries the revision it started from. If someone else has changed the configuration since, the submission is rejected instead of overwriting their work.

1. **Submit.** Edit the content in **Configuration** and review the diff. If you work alone, publish directly and the change takes effect immediately.
2. **Approve.** With `Orbit__RequireApproval=true` on the server, changes must be submitted as requests. Another administrator reviews the diff and approves it.
3. **Canary.** A request can specify a percentage, such as 20%. Included clients read the new value, and everyone else keeps the old one. The client ID determines who is included, so set `OrbitClient:ClientId` in applications that take part. You can also [target IP ranges or labels](docs/releases.en.md#target-ips-or-labels) to start with certain machines.
4. **Promote or cancel.** Promote the release if everything looks good. Otherwise cancel it, and the included clients return to the original version.

To undo a full release, publish an earlier version from its history. Deleted configuration can be restored from the **Recycle bin**. Orbit keeps the last 30 changes for each key. See [releases and recovery](docs/releases.en.md) for the steps and rules.

## Features and limits

| Area | What you can do | Limits |
| --- | --- | --- |
| [Applications](docs/applications.en.md) | Track owners, teams, versions, dependencies, services, and configuration | The graph shows only direct dependencies you declare. It doesn’t measure actual calls |
| [Service discovery](docs/api.en.md) | Register ephemeral or persistent instances, run health checks, set weights, filter by zone, set a [protection threshold](docs/api.en.md#protection-threshold), and change instances in bulk | You can [subscribe by pattern](docs/streams.en.md#subscribe-to-many-services-or-configurations-by-pattern) to many services. The group can’t be a pattern |
| [Configuration releases](docs/releases.en.md) | Check revisions, review diffs, approve changes, run canaries by percentage, IP, or label, roll back, and restore deleted keys | Each key can have up to 10 canaries at once |
| [Subscriptions](docs/streams.en.md) | Stream service and configuration updates over SSE, long-poll for configuration, and inspect active subscriptions | Reconnecting restores the current state. Intermediate events may be skipped |
| [Configuration transfers](docs/capacity.en.md) | Clone across namespaces, set quotas, and import or export in bulk | Large imports can be split into files. Each file commits independently |
| [Access control](docs/identity.en.md) | Manage user and service accounts, share roles, rotate credentials, grant resource access, and audit changes | No LDAP or single sign-on integration |

Orbit has its own [HTTP API](docs/api.en.md), [C# SDK](docs/client.en.md), and [SDKs for other languages](docs/sdks.en.md). It isn’t compatible with clients for Nacos or similar products. Before you plan a migration, read [before choosing a platform](docs/comparison.en.md#before-choosing-a-platform) and the [feature comparison with open-source Nacos](docs/comparison.en.md). Load tests cover up to 10,000 instances on one node. See the [performance measurements](docs/performance.en.md#benchmark-with-thousands-of-instances) for the data and known limits.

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

| Deployment | Good for | What you need |
| --- | --- | --- |
| **Single host** | Evaluation, development, or a single server | [SQLite](docs/sqlite.en.md). Keep the data directory safe |
| **Multiple nodes** | Staying available when one node stops | [PostgreSQL](docs/postgresql.en.md), [MySQL](docs/mysql.en.md), or [SQL Server](docs/sqlserver.en.md). Nodes share a database and cluster ID. Each node needs a unique node ID |
| **Remote standby** | Recovering when the primary database’s site is lost | A separate, empty database. Snapshots update it asynchronously. Before promoting it, isolate the old primary and [check replication progress](docs/recovery.en.md) |
| **Writer verification** | Having a third party confirm which database may accept writes | An etcd cluster with at least three members. See [write consensus](docs/consensus.en.md) |

Nodes don’t talk to each other. They coordinate through the shared database, so production also needs [automatic database failover](docs/operations.en.md#fail-over-the-database-automatically). One database can host several clusters, and their cluster IDs keep the data apart. To try multiple nodes on your own computer, run the [two-cluster, three-node example](deploy/README.en.md) with Docker Compose.

For installation with Docker, systemd, or Kubernetes, see [Deployment](docs/deployment.en.md). To compare the four databases, see [Choose a database](docs/databases.en.md).

### Before you go live

1. **Use separate accounts.** Create an [account](docs/identity.en.md) for each person and application, and don’t share the administrator password. With several nodes, set `Orbit__AdminToken` to the same value on each of them.
2. **Use HTTPS.** If a reverse proxy provides HTTPS, also [register its address](docs/operations.en.md#access-through-an-https-reverse-proxy). Console sign-in fails without it.
3. **Encrypt sensitive configuration.** Content is stored in plain text by default. Set `Orbit__ConfigKeys` to [encrypt it](docs/releases.en.md). Back up the keys separately. Encrypted content can’t be read without them.
4. **Limit connection pools.** With multiple nodes, keep the combined number of connections below the database limit. See [database connection pools](docs/operations.en.md#set-the-database-connection-pool).
5. **Plan backups.** Set up snapshots as described in [backup and failover](docs/recovery.en.md), and rehearse a recovery.
6. **Add monitoring.** Collect `/metrics` and configure alerts with the [operations guide](docs/operations.en.md).

See [server settings](docs/settings.en.md) for every parameter and its default.

## Common questions

<details>
<summary>The OrbitHub.Extensions package can’t be found</summary>

The packages come from nuget.org. Run `dotnet nuget list source` and check that `https://api.nuget.org/v3/index.json` is enabled. If you use a company feed or a mirror, check that it has the package.

</details>

<details>
<summary>The application fails to start because a configuration is missing</summary>

`AddConfig` requires the configuration to exist. Check the key, namespace, and group, which default to `public` and `DEFAULT_GROUP`. Also check that the application’s account can read it. Pass `optional: true` if the configuration may be absent for a while.

</details>

<details>
<summary>I published a change, but the application still uses the old value</summary>

- Read the value through `IOptionsMonitor<T>` or `IOptionsSnapshot<T>`. `IOptions<T>` never changes after the first read.
- Check that the release isn’t a canary. During a canary, applications without a `ClientId` or `Labels` always read the original value.
- Check the application log. If the content can’t be read or has the wrong type, such as text where a number belongs, the application keeps its current values and logs an error.

</details>

<details>
<summary>Which value wins if I also set an environment variable?</summary>

Later configuration sources win, so by default Orbit overrides `appsettings.json`, environment variables, and the command line. To give environment variables priority, call `builder.Configuration.AddEnvironmentVariables()` again after `AddConfig`.

</details>

<details>
<summary>The service is registered, but other machines can’t reach it</summary>

Without an explicit `ip`, the application registers the local address it uses to reach Orbit. If `Endpoints` contains `127.0.0.1`, it also registers as `127.0.0.1`, which only works on the same machine. Use an Orbit address that other machines can reach. Behind NAT or port mapping, set `ip` and `port` in `AddRegistration`. The application must also listen on an external interface, not only on `localhost`.

</details>

<details>
<summary>After a crash, the application takes a while to reappear in the service list</summary>

The previous lease hasn’t expired yet. The SDK waits for it, about 30 seconds at most by default, so it never replaces a process that is still running. A normal exit deregisters the instance and avoids the wait. With [removal on disconnect](docs/discovery.en.md#remove-an-instance-right-after-a-crash), a crashed instance is removed within seconds and a restart does not have to wait either.

</details>

<details>
<summary>How should I separate development, testing, and production?</summary>

Ideally, give each environment its own server and database. To share one server, use namespaces, set `OrbitClient:NamespaceId` in each application, and grant access by namespace. Different cluster IDs isolate data within one database, but those clusters still fail together if the database does.

</details>

<details>
<summary>Console sign-in returns 403 behind an HTTPS domain</summary>

Orbit needs to know which reverse proxy to trust. Set `Orbit__TrustedProxies` to the proxy’s IP address, and have the proxy pass `Host`, `X-Forwarded-Proto`, and `X-Forwarded-For`. See [access through an HTTPS reverse proxy](docs/operations.en.md#access-through-an-https-reverse-proxy) for an nginx example.

</details>

For more problems, see [Troubleshooting](docs/troubleshooting.en.md). For codes returned by the API, see [error codes](docs/errors.en.md).

## Documentation

**Connect applications**

| Guide | Contents |
| --- | --- |
| [Quickstart](docs/quickstart.en.md) | Register, discover, publish, and watch from the command line |
| [Core concepts](docs/concepts.en.md) | Clusters, namespaces, instances, leases, revisions, and canaries |
| [Service discovery](docs/discovery.en.md) | An instance from registration to removal, and traffic control during releases and failures |
| [Hosting](docs/hosting.en.md) | OrbitHub.Extensions: configuration sources, automatic registration, and calls by service name |
| [C# client](docs/client.en.md) | OrbitHub.Client: leases, subscriptions, configuration, and offline snapshots |
| [Gateways](docs/gateways.en.md) | OrbitHub.Yarp and OrbitHub.Ocelot: routes, weights, and local verification |
| [SDKs for other languages](docs/sdks.en.md) | Installation, examples, and behavior for Java, Go, Python, and Node.js |
| [Find services through DNS](docs/dns.en.md) | Programs without an SDK, Nginx, and Kubernetes find services by domain name |
| [Local override file](docs/override.en.md) | Make applications use given addresses and configuration when Orbit is unavailable |
| [HTTP API](docs/api.en.md) · [OpenAPI](docs/openapi.en.yaml) · [Error codes](docs/errors.en.md) | API definitions, sample requests, and error handling |
| [Live subscriptions](docs/streams.en.md) | SSE events, incremental updates, long polling, and the subscription directory |

**Use the console**

| Guide | Contents |
| --- | --- |
| [Console guide](docs/console.en.md) | What each page is for and how to use it |
| [Applications](docs/applications.en.md) | Record applications, owners, and dependencies |
| [Releases and recovery](docs/releases.en.md) | Approvals, canaries, rollback, encryption, and restoring deleted keys |
| [Cloning and capacity](docs/capacity.en.md) | Clone across namespaces, set quotas, and import or export |
| [Accounts and access](docs/identity.en.md) | User and service accounts, credential rotation, and grants |

**Deploy and operate**

| Guide | Contents |
| --- | --- |
| [Server settings](docs/settings.en.md) | Every parameter, default, and allowed value |
| [Deployment](docs/deployment.en.md) · [Docker Compose example](deploy/README.en.md) | A single Docker container, systemd, multiple nodes with Compose, and Kubernetes |
| [Choose a database](docs/databases.en.md) | Compare [SQLite](docs/sqlite.en.md), [PostgreSQL](docs/postgresql.en.md), [MySQL](docs/mysql.en.md), and [SQL Server](docs/sqlserver.en.md), and move between them |
| [Operations](docs/operations.en.md) | Rollout steps, reverse proxies, monitoring, alerts, and node management |
| [Troubleshooting](docs/troubleshooting.en.md) | Startup, sign-in, service discovery, configuration, and performance problems |
| [Backup and failover](docs/recovery.en.md) · [Write consensus](docs/consensus.en.md) | Remote standby, recovery drills, and writer verification |
| [Upgrades](docs/upgrade.en.md) | Upgrade order, backups, and rollback |

**Evaluate and contribute**

| Guide | Contents |
| --- | --- |
| [Feature comparison](docs/comparison.en.md) · [Performance](docs/performance.en.md) | Gaps compared with Nacos, measured capacity, and known limits |
| [Architecture](docs/architecture.en.md) · [Engineering review](docs/review.en.md) | Request flow, transactions and locks, tables, and known issues |
| [Test matrix](docs/testing.en.md) · [Contributing](CONTRIBUTING.en.md) | Test commands, code conventions, and publishing |

## Development and testing

| Project | Responsibility |
| --- | --- |
| `src/Orbit.Domain` | Business rules, with no database or HTTP dependency |
| `src/Orbit.Application` | Coordinates use cases and defines the storage interfaces they need |
| `src/Orbit.Infrastructure` | Implements storage, cluster coordination, and recovery with Dapper |
| `src/Orbit` | HTTP API, authentication, and the console |
| `src/Orbit.Client`, `src/Orbit.Extensions`, `src/Orbit.Yarp`, `src/Orbit.Ocelot` | The four packages published to NuGet |
| `sdk` | SDKs for Java, Go, Python, and Node.js, verified by the same acceptance tests |
| `examples` | A runnable example for each package |

Run the full test suite before you submit a change. It requires Python 3.10+, Node.js 22+, and the .NET 10 SDK.

```bash
python3 tests/verify.py
node --test tests/*.test.cjs
```

The [test matrix](docs/testing.en.md) covers cross-database migrations, Windows LocalDB, and three-node failover drills. Read the [contributing guide](CONTRIBUTING.en.md) before you change the code.

## License

Orbit is available under the [MIT License](LICENSE).
