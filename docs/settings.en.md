# Orbit 0.0.6 server settings

[简体中文](settings.md) · **English**

[Home](../README.en.md) · [Deployment](deployment.en.md) · [Choose a database](databases.en.md) · [Accounts and access](identity.en.md) · [Operations](operations.en.md) · [Backup and recovery](recovery.en.md)

Running `dotnet run --project src/Orbit` starts a local-only SQLite node at `http://127.0.0.1:8848`. The console and the API require a username and password. The administrator is `admin`, and its password is generated on first start and written to the startup log. Orbit stores configuration content in plaintext by default.

| Scenario | What to configure |
| --- | --- |
| Try Orbit on one machine | Choose a persistent `DataDirectory`. The generated administrator password is stored there too |
| Serve the same resources from two nodes | Use the same writable database, `ClusterId`, and instance lease settings. Give each node a unique `NodeId` |
| Assign team permissions in the console | Sign in as `admin` and grant permissions through account management. Use the same `AdminToken` on all nodes and share `KeyDirectory` |
| Store sensitive configuration | Deploy `ConfigKeys`, plan rotation, and check that every node serving this cluster can read existing ciphertext |
| Schedule backups and maintain a standby | Designate one node to publish backups. Set the path, separate key, and interval under `Recovery` |

## Configuration sources

At startup the server reads [appsettings.json](../src/Orbit/appsettings.json), environment variables, and command-line settings. Command-line settings take precedence over environment variables, which take precedence over the application configuration file. Restart the process after changing these settings. Log levels, traffic limits, and some switches can also be [changed without a restart](operations.en.md#change-settings-without-a-restart). Runtime operations such as updating grants through the account API and publishing application configuration take effect without a restart.

All three examples below set the node name to `alpha-1`. In environment variables, double underscores separate configuration levels. Inject connection strings, passwords, and keys through the deployment environment. Keep them out of source control, command-line arguments, and logs.

| Source | Example |
| --- | --- |
| JSON | `{"Orbit":{"NodeId":"alpha-1"}}` |
| Environment variable | `Orbit__NodeId=alpha-1` |
| Command line | `dotnet run --project src/Orbit -- --Orbit:NodeId alpha-1` |

### Mount a configuration file in Docker

You can prepare a configuration file before the container starts and mount it at `/app/appsettings.Production.json`. Include only the settings you want to change. The rest come from `appsettings.json` in the image. For example, create `orbit.json` in the current directory.

```json
{
  "Orbit": {
    "AllowRemote": true,
    "AdminToken": "<random-admin-password>",
    "ClusterId": "prod",
    "NodeId": "prod-1",
    "Provider": "PostgreSQL",
    "ConnectionString": "Host=db.example.internal;Port=5432;Database=orbit;Username=orbit;Password=...;Maximum Pool Size=30"
  }
}
```

Build the image from the repository root and start the container. With a published image, skip the build and replace the final `orbit` with the [image address](deployment.en.md#get-the-image).

```bash
docker build --tag orbit .
docker run --detach --name orbit --publish 127.0.0.1:8848:8848 \
  --volume "$PWD/orbit.json:/app/appsettings.Production.json:ro" \
  --volume orbit-data:/var/lib/orbit/data \
  --volume orbit-keys:/var/lib/orbit/keys \
  orbit
```

- **Environment variables take precedence.** The image already sets the listening address, data directory, and key directory through environment variables. Changing these three in the file has no effect. Use `--env` instead.
- **File permissions.** The container runs as an unprivileged user that must be able to read the file. Find the user ID with `docker run --rm --entrypoint id orbit -u`, make that ID the owner of the file, and set its mode to `0400`. The file contains passwords, so keep it out of source control.
- **Restart to apply.** After changing the file, run `docker restart orbit`.
- **Server settings only.** Your applications' configuration is stored in the database. Add it after startup through the console or the [bulk import endpoint](api.en.md).

## Listening addresses and clusters

| Environment variable | Default | Rules |
| --- | --- | --- |
| `ASPNETCORE_URLS` | `http://127.0.0.1:8848` | Uses the host's `urls` setting. Separate absolute HTTP(S) URLs with semicolons. Omit user information |
| `Orbit__AllowRemote` | `false` | When disabled, listeners and clients must use loopback addresses. Host must be localhost or a loopback IP. Authentication cannot be turned off when remote access is enabled |
| `Orbit__TrustedProxies` | Not set | Proxies allowed to submit `X-Forwarded-For` and `X-Forwarded-Proto`, as comma-separated IPs or CIDR ranges. When not set, all forwarded headers are ignored. Requires `Orbit__AllowRemote`. Does not accept `/0` or hostnames |
| `Orbit__ClusterId` | `default` | Scopes data within a database. Use 1 to 100 ASCII letters, digits, periods, underscores, or hyphens |
| `Orbit__NodeId` | Machine name, a hyphen, and the first listening port | Same character rules as the cluster ID. Must be unique among live nodes in the cluster |
| `Orbit__AdvertisedAddress` | First listening address | Address displayed in the node list. Use an absolute HTTP(S) URL up to 512 characters without user information, a query string, or a fragment |
| `Orbit__PeerAddress` | Same as `Orbit__AdvertisedAddress` | Address that other nodes use to reach this node, in the same format. Nodes use it to [send each other instance changes](operations.en.md#how-nodes-stay-consistent) during a database outage. It must lead to this node, not to a load balancer. Requests do not use a proxy and do not follow redirects |

To accept connections from other machines, explicitly configure a non-loopback listener as well. For HTTPS, provide a certificate to the host or gateway. If the browser sends an `Origin` header, its scheme, host, and port must match the request as received by the application. When a proxy provides HTTPS, [register its address](operations.en.md#access-through-an-https-reverse-proxy), then verify login, writes, and cookie forwarding first.

The [Dockerfile](../Dockerfile) sets the listener to `http://0.0.0.0:8848`, the data directory to `/var/lib/orbit/data`, and the ticket key directory to `/var/lib/orbit/keys`. For this listener, explicitly supply `Orbit__AllowRemote=true`. The [Compose example](../deploy/compose.yaml) sets it together with an administrator password and publishes the port only on the host's loopback interface.

## Storage and operating mode

| Environment variable | Default | Rules |
| --- | --- | --- |
| `Orbit__Provider` | `SQLite` | Accepts `SQLite`, `PostgreSQL`, `MySQL`, or `SqlServer` (alias `mssql`). Ignores case and surrounding whitespace. PostgreSQL also accepts `postgres` and `pgsql` |
| `Orbit__Mode` | `Standalone` for SQLite, `Cluster` for external databases | All four providers support Cluster. Only SQLite supports Standalone. Case-insensitive |
| `Orbit__DataDirectory` | `data` | SQLite uses `orbit.db` in this directory. Standalone also holds an exclusive handle to `server.lock` |
| `Orbit__ConnectionString` | Unset | PostgreSQL, MySQL, and SQL Server require a nonempty connection string. SQLite uses the data directory to locate its file and rejects nonempty connection strings. [Limit the connection pool](operations.en.md#set-the-database-connection-pool) when running several nodes |

The application resolves relative paths from the content root. Keep the data directory, ticket key directory, and backup files outside `wwwroot`. For deployment across machines, choose PostgreSQL, MySQL, or SQL Server. SQLite Cluster mode supports testing multiple processes on one machine. Restarting Standalone clears ephemeral instances and preserves persistent instances, configurations, and accounts.

Create external databases in advance. The account needs permission to create tables and indexes and to read and write application data. PostgreSQL initialization uses a transaction-scoped advisory lock. MySQL uses a connection-scoped named lock and creates InnoDB tables with `utf8mb4_bin`. Startup checks required columns and types.

If the database is unreachable at startup, the server retries for about one minute and logs the reason. This covers network failures, connection timeouts, and a database that is still starting. The server does not listen on its port during this time. If it still cannot connect, the process exits, so let your platform restart it. A wrong account, password, or certificate makes it exit immediately.

### Keep working during a database outage

| Environment variable | Default | Rules |
| --- | --- | --- |
| `Orbit__OutageReadMinutes` | 30 | 0 to 1440. How many minutes a node may keep working from memory after the database becomes unavailable. 0 turns this off, including registration and service lookups |
| `Orbit__OutageServices` | `true` | Whether applications can register ephemeral instances and look up services during a database outage. With `false`, only configuration reads work. Use the same value on every node of a cluster |
| `Orbit__OutageCacheMb` | 64 | 1 to 4096. Memory limit for content in the copy. Configurations beyond it cannot be read during an outage |

This applies to PostgreSQL, MySQL, and SQL Server. SQLite does not use these features. The [operations guide](operations.en.md#keep-working-during-a-database-outage) lists what each type of request returns during an outage.

### Reads from node memory

| Environment variable | Default | Rules |
| --- | --- | --- |
| `Orbit__ReadCacheMb` | 64 | 0 to 4096. Memory limit for recently read configurations and instance lists. 0 turns this off, so every read uses the database |

This works with all four databases. It serves only requests that accept content up to 1 second old. SDKs declare this automatically, and the [architecture guide](architecture.en.md#reads-from-node-memory) gives the rules. Raise the limit if the configurations and instance lists in regular use exceed it.

**Changing the provider, connection string, or cluster ID selects a different target and leaves existing data in place.** To move data across databases, follow the [snapshot restore procedure](recovery.en.md).

Choose one of the three Bash examples to start a node. Each listens only on loopback. The external database examples assume the platform has supplied a provider-specific connection string and administrator password. For a first trial, use a dedicated empty database.

```bash
# SQLite standalone
Orbit__DataDirectory="$PWD/.orbit-local" dotnet run --project src/Orbit

# PostgreSQL connection fields include Host, Port, Database, Username, and Password
Orbit__Provider=PostgreSQL Orbit__ConnectionString="${ORBIT_PG_DSN:?Provide a PostgreSQL connection string}" \
  Orbit__ClusterId=alpha Orbit__NodeId=alpha-1 Orbit__AdminToken="${ORBIT_ADMIN_TOKEN:?Provide an administrator password}" \
  dotnet run --project src/Orbit

# MySQL connection fields include Server, Port, Database, User ID, and Password
Orbit__Provider=MySQL Orbit__ConnectionString="${ORBIT_MYSQL_DSN:?Provide a MySQL connection string}" \
  Orbit__ClusterId=beta Orbit__NodeId=beta-1 Orbit__AdminToken="${ORBIT_ADMIN_TOKEN:?Provide an administrator password}" \
  dotnet run --project src/Orbit
```

For [SQL Server deployment and verification](sqlserver.en.md), set `Orbit__Provider=SqlServer`. Use the same default schema across the cluster. A transaction-scoped `sp_getapplock` serializes startup migrations. Text columns use Unicode and a case-sensitive collation.

### Optional write consensus

| Environment variable | Default | Purpose |
| --- | --- | --- |
| `Orbit__Consensus__Endpoints` | Unset | Comma-separated list of 3 to 9 etcd v3 gateway root URLs. Remote endpoints require HTTPS. Local loopback permits HTTP. Stop other nodes in the cluster before first use |
| `Orbit__Consensus__Token` | Unset | Optional gateway Authorization value. Inject it through the runtime environment. Replace it and restart when it expires |

After initial binding, removing the endpoints does not remove the binding. Before enabling it, read [write consensus and handoff](consensus.en.md) and plan capacity and response procedures for loss of quorum.

## Two types of leases

Server node renewals determine cluster membership. Application instance renewals determine endpoint visibility in discovery. Both use integer milliseconds. Adjusting one set of values leaves the other unchanged.

| Environment variable | Default | Validation and effect |
| --- | --- | --- |
| `Orbit__NodeHeartbeatMs` | 2000 | 100 to 60000. Interval between node renewals in the shared database. If no node renews for three intervals, Orbit treats it as a database outage and [pauses instance leases](operations.en.md#keep-working-during-a-database-outage) |
| `Orbit__NodeTimeoutMs` | 10000 | At least 3 times the node heartbeat interval. The member goes offline at this threshold |
| `Orbit__DrainSeconds` | 0 | Seconds to keep serving after a stop signal, from 0 to 300. Long-lived connections [move to other nodes](operations.en.md#move-long-lived-connections) during this time, and readiness checks return 503. With 0 the node stops at once |
| `Orbit__UnhealthyAfterMs` | 15000 | At least 300. An ephemeral instance becomes unhealthy after this long without contact |
| `Orbit__ExpireAfterMs` | 30000 | Must exceed the unhealthy threshold. Ephemeral instances disappear from discovery at this threshold |
| `Orbit__DisconnectGraceMs` | 2000 | 1000 to 60000, or 0. How long the connection of an instance may stay closed before the instance is removed, for applications that [enable removal on disconnect](discovery.en.md#remove-an-instance-right-after-a-crash). With 0 nothing is removed early. Use the same value on all nodes |

The recommended application heartbeat interval is `min(5000, UnhealthyAfterMs / 3)` with integer division rounded down. Clients should use `intervalMs` from the renewal response. Every third node renewal removes expired instances and audit records older than 30 days. Reads check instance expiration directly.

All nodes in a cluster must share the operating mode and application instance lease settings. To change application leases in Cluster mode, stop all nodes, wait for the old leases to expire, and run `Orbit__Recovery__Action=lease` with the new thresholds. Changing the values clears node records and ephemeral instances while preserving persistent instances. Restart all nodes with the new thresholds. In Standalone mode a restart applies the new thresholds.

## Authentication, authorization, and approval

| Environment variable | Default | Behavior |
| --- | --- | --- |
| `Orbit__AdminToken` | Generated with SQLite, required with an external database | Password of the administrator `admin`, who can manage accounts, namespaces, offline nodes, and other clusters in the same database, and review other users' requests |
| `Orbit__WriterToken` | Unset | Password of an optional shared account, `writer`, with read and write access to all application resources in the ingress cluster. No administrative operations |
| `Orbit__ReaderToken` | Unset | Password of an optional shared account, `reader`, with read access to all application resources in the ingress cluster and permission to watch configuration |
| `Orbit__AllowAnonymous` | `false` | `true` turns authentication off. The console and API then need no account, and every local request has administrator access. Use it only for isolated local tests. It cannot be combined with `Orbit__AllowRemote=true` or a role password |
| `Orbit__KeyDirectory` | Unset | Cookie protection keys stay in the current process by default. A configured directory requires read and write access |
| `Orbit__RequireApproval` | `false` | Authentication must stay on. Direct configuration publishing, deletion, import, and restore return 409. Submit a request for another [approver](identity.en.md#set-up-approvers) to approve |
| `Orbit__ConfigKeys` | Unset | Content is unencrypted by default. When enabled, protects stable configuration content, historical revisions, and release request bodies |

The three passwords must be distinct. Each must contain 24 to 512 printable, non-whitespace ASCII characters. Setting `writer` or `reader` also requires `Orbit__AdminToken`. With SQLite and no value set, the first start generates the administrator password, writes it to the startup log, and saves it in the `admin-password` file in the data directory. See [Administrator account](identity.en.md#administrator-account). With authentication turned off, you cannot manage dynamic accounts or switch to other clusters in the database. To isolate teams, keep `admin` for administrators and create [personal and service accounts](identity.en.md). Avoid giving shared accounts with cluster-wide access to application teams.

The console cookie is `orbit.<ClusterId>` with HttpOnly and SameSite=Strict. Secure is set when the application receives the request over HTTPS directly or a registered proxy reports HTTPS. Sessions expire after four hours with no sliding renewal. Multiple nodes must share the key directory, cluster ID, and administrator password. After you change a password and restart, updated nodes reject tickets issued with the old one. When grants change or a dynamic account is revoked, other nodes recheck the account version on the next request.

**Content keys.** `Orbit__ConfigKeys` accepts comma-separated Base64 strings. Each must decode to a distinct 32-byte key. The first key encrypts new writes with AES-256-GCM. The other keys read earlier versions. At startup the node rewrites configuration and request bodies in its own cluster in batches when they still use an older key. Revision numbers stay unchanged. Supply the corresponding keys for all existing ciphertext. Protect legacy SQLite import tables, metadata, audit records, console exports, and other backups separately.

**Rotation.** Use consistent keys and approval policies across each cluster and its cross-cluster administration endpoints. First, have every relevant node load a key ring containing both old and new keys with the old key first. Then stop all nodes in the target cluster, move the new key to the first position everywhere, and restart. Verify migration and reads in every cluster. Keep a controlled copy of the old key for earlier backups. See [configuration releases](releases.en.md) for content encryption and release policies.

## Active health checks for persistent instances

By default there are no probe targets. Operators can configure fixed endpoints in the `Orbit:HealthChecks` array. A node accepts up to 256 targets and cannot specify an instance twice. Several nodes may check the same target. If one of them stops, the others continue, and the endpoint simply receives more requests. If the nodes see different results because of their networks, the health status keeps changing. Let only one node check the target in that case. Merge the following fragment into the application configuration file.

```json
{
  "Orbit": {
    "HealthChecks": [
      {
        "Service": "orders",
        "Ip": "127.0.0.1",
        "Port": 18081,
        "Path": "/health",
        "IntervalMs": 10000,
        "TimeoutMs": 2000,
        "Successes": 2,
        "Failures": 3
      }
    ]
  }
}
```

For the first item, use environment variable names such as `Orbit__HealthChecks__0__Service`. The second item has index 1. Each field below belongs to an array item.

| Field | Default | Rules |
| --- | --- | --- |
| `Service`, `Ip`, `Port` | Required | Registered service name, IPv4 or IPv6 address, and port from 1 to 65535 |
| `NamespaceId`, `Group`, `Zone` | `public`, `DEFAULT_GROUP`, `DEFAULT` | All three must match the registration |
| `Scheme` | `http` | How to check: lowercase `http`, `https`, `tcp`, or `mysql`. The last two are available from 0.0.7 |
| `Path` | `/health` | For `http` and `https`. Starts with a single slash. No query string, fragment, backslash, or control characters |
| `Username`, `Password`, `Database` | None | For `mysql`. `Username` is required |
| `Query` | `SELECT 1` | For `mysql`. The query to run after signing in |
| `IntervalMs` | 10000 | 500 to 3600000 |
| `TimeoutMs` | 2000 | 100 to the current `IntervalMs` |
| `Successes` | 2 | Consecutive successes, 1 to 100 |
| `Failures` | 3 | Consecutive failures, 1 to 100 |

Only registered, enabled instances with `ephemeral=false` receive probes. Probes do not register instances automatically, and registration requests cannot override probe addresses. If a field has no effect for the chosen scheme, the node does not start and its log names the field.

| Scheme | What counts as healthy | Suitable for |
| --- | --- | --- |
| `http`, `https` | A GET request returns 2xx. Only the response headers are read. Redirects are not followed, and an invalid certificate counts as a failure | Applications with a health path |
| `tcp` | A connection can be opened. It is closed at once without sending data | Redis, message queues, and other programs without an HTTP endpoint |
| `mysql` | Signing in works and the query returns a row whose first column is not 0, an empty string, or `NULL` | MySQL and compatible databases |

Every MySQL check opens a new connection, so it also detects an invalid password or an exhausted connection limit. Create an account that can only sign in, and do not reuse the account of an application. To send traffic only to the primary that accepts writes, let the query test the read-only state:

```json
{
  "Service": "orders-db",
  "Ip": "10.0.0.21",
  "Port": 3306,
  "Scheme": "mysql",
  "Username": "orbit_health",
  "Password": "injected from the secrets of your platform",
  "Query": "SELECT @@global.read_only = 0"
}
```

Register the primary and the replicas as persistent instances of `orders-db` and check each of them this way. After a failover the new primary becomes healthy and the old one unhealthy, and queries and subscriptions with `availableOnly=true` follow. By default a target has to fail 3 times, once every 10 seconds. Reduce `IntervalMs` to switch faster.

The [alert](operations.en.md#active-health-checks-for-persistent-instances) shows why a check failed, such as “cannot connect”, “timed out”, “HTTP 503”, or `MySQL 1045`. The last one is a MySQL error number. 1045 means an incorrect username or password.

## Snapshots and offline maintenance

| Environment variable | Default | Rules |
| --- | --- | --- |
| `Orbit__Recovery__Action` | `serve` | Accepts the six actions below, case-insensitively |
| `Orbit__Recovery__IntervalSeconds` | 0 | 0 to 86400. In serve mode 0 disables scheduled backups. In follow mode the value must be positive |
| `Orbit__Recovery__MaxAgeSeconds` | 300 | At least 1. Orbit refuses promotion when the standby snapshot exceeds this age. Raise it to match the [import time](recovery.en.md#set-up-cross-region-file-transfer) when you have a lot of data |
| `Orbit__Recovery__Path` | `backup/latest.orbit` | File outside the static asset directory with a lowercase `.orbit` extension |
| `Orbit__Recovery__Key` | Unset | Separate 32-byte key encoded in Base64, required to read or write snapshots |

Only `serve` provides HTTP service. Every action first reads the common deployment options. Check the target database, cluster ID, mode, and leases when running offline commands as well. The [recovery guide](recovery.en.md) covers step order, restore checks, and switchover conditions.

| Action | Purpose |
| --- | --- |
| `serve` | Normal startup. An interval greater than 0 enables background backups and requires a snapshot path and key |
| `backup` | Export one snapshot of the current cluster from the primary and exit |
| `restore` | Apply a snapshot to a dedicated standby. Start with an empty database on first use. The target remains a standby after restore |
| `follow` | Periodically read and apply newer snapshots and record the snapshot timestamp |
| `promote` | Explicitly promote the standby after isolating the old primary. Requires an applied snapshot within the allowed age |
| `lease` | Change Cluster mode instance leases with no online members. Preserves persistent instances |

## Traffic limits

Unlimited by default. Each node counts on its own, and 0 means no limit. See [Limit the traffic of a node](operations.en.md#limit-the-traffic-of-a-node) for choosing values.

| Environment variable | Default | Effect |
| --- | --- | --- |
| `Orbit__Limits__Mode` | `Off` | `Observe` only counts what exceeds a limit. `Enforce` rejects it with 429 |
| `Orbit__Limits__Connections` | 0 | Total push connections and long polls held at the same time |
| `Orbit__Limits__ConnectionsPerIp` | 0 | Push connections and long polls held by one source IP |
| `Orbit__Limits__ReadsPerSecond` | 0 | Reads of single configurations and instance queries per second |
| `Orbit__Limits__RegistrationsPerSecond` | 0 | Instance registrations and changes per second |
| `Orbit__Limits__ManagementPerSecond` | 0 | Other requests per second, such as publishing configuration, listing, and console actions |
| `Orbit__Limits__RequestsPerIpPerSecond` | 0 | Requests per second from one source IP, covering all three kinds above |

Heartbeats, deregistration, sign-in, node identity, health checks, metrics, and runtime settings are never limited.

## DNS server

Off by default. Available from 0.0.7. See [Find services through DNS](dns.en.md).

| Environment variable | Default | Effect |
| --- | --- | --- |
| `Orbit__Dns__Listen` | empty | Listening address such as `127.0.0.1:8653`, separated by commas if there are several. Uses both UDP and TCP. Addresses other than the local machine also need `Orbit__AllowRemote=true` |
| `Orbit__Dns__Suffix` | `orbit` | Suffix of the names. Only queries ending with it are answered |
| `Orbit__Dns__Namespaces` | `public` | Namespaces that can be looked up, separated by commas. Names without a namespace refer to the first one |
| `Orbit__Dns__TtlSeconds` | 5 | Seconds that callers may cache a result, 0 to 300 |

DNS queries carry no account, so restrict which machines can reach this port.

## Fixed limits and troubleshooting

The following values are set in code and have no startup switches. For request fields and pagination parameters, see the [HTTP API](api.en.md).

| Item | Limit |
| --- | --- |
| Login | At most 12 attempts per node per source IP per minute. Excess attempts return 429. Users behind an unregistered proxy share one allowance |
| Requests and identifiers | Request body up to 1 MiB, resource identifiers generally 1 to 200 characters, namespace descriptions up to 400 characters |
| Instances | Weight 0 to 10000, serialized string metadata up to 16 KiB |
| Configuration | UTF-8 content up to 256 KiB, last 30 revisions per key including deletions |
| Long polling | 1 to 256 items per batch, wait 0 to 30000 milliseconds, default 30000 |
| Pagination | Page numbers 1 to 1000000. Services default to 20 per page, maximum 1000. Configurations default to 50 and exports to 100, both capped at 100 |
| Audit | Latest 100 events in the overview. Cursor queries default to 50 and allow up to 200. Administrators only |

After startup, run `curl -fsS --max-time 5 http://127.0.0.1:8848/health`. The check covers the age of the process's last renewal, session ownership in the database, and node lease validity. Database queries have a two-second timeout. For 503 responses, check database connectivity, node renewal, and [runtime metrics](operations.en.md). If the process exits before listening, read the first startup error and check [host options](../src/Orbit/Hosting/ServerOptions.cs), [probe targets](../src/Orbit/Hosting/ProbeTarget.cs), [recovery options](../src/Orbit/Hosting/RecoveryOptions.cs), and [content keys](../src/Orbit.Infrastructure/Persistence/ConfigProtection.cs).
