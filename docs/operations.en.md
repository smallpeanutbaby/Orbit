# Orbit operations guide

[简体中文](operations.md) · **English**

**Start by checking the scope of the incident.** The console header shows which server cluster and namespace you are managing. Node details and audit events belong to the selected cluster. Entry node alerts, `/health`, `/metrics`, and `/api/v1/identity` describe the process that handled the request. When troubleshooting a single node, connect directly to its address so a load balancer cannot distribute consecutive requests across processes.

## First deployment

For installation with containers, systemd, or Kubernetes, see [Deployment](deployment.en.md). First provision a dedicated [PostgreSQL](postgresql.en.md#prepare-the-database), [MySQL](mysql.en.md#prepare-the-database), or [SQL Server](sqlserver.en.md#prepare-the-database) database for Orbit. Table creation and migrations require DDL permissions. Routine reads and writes require appropriate table and sequence permissions. Keep database credentials out of shell history and source control.

This PostgreSQL example listens on the local machine. The runtime environment supplies the connection string, administrator password, and configuration keys. For MySQL, use `Orbit__Provider=MySQL` and a MySqlConnector connection string. See [deployment settings](settings.en.md) for details.

```bash
export Orbit__Provider=PostgreSQL Orbit__Mode=Cluster
export Orbit__ClusterId=orders Orbit__NodeId=orders-01
export Orbit__ConnectionString="${ORBIT_DATABASE:?missing database connection}"
export Orbit__AdminToken="${ORBIT_ADMIN_TOKEN:?missing admin password}"
export Orbit__ConfigKeys="${ORBIT_CONFIG_KEYS:?missing config keyring}"
export Orbit__AdvertisedAddress=http://127.0.0.1:8848
dotnet run --project src/Orbit -c Release --no-restore
```

1. Start one node and wait for `/health` to return 200. Check the identity, database, version, and expected application data. If table creation fails, inspect the startup logs before restarting.
2. Additional nodes must share the database, cluster ID, lease settings, administrator password, approval policy, and configuration encryption keys. Give each node its own `NodeId`, listening address, and advertised address. To reuse browser sessions across nodes, persist and share the cluster’s `KeyDirectory`.
3. For remote connections, explicitly set `Orbit__AllowRemote=true` and use a management network with TLS. If a proxy provides HTTPS, register its address as described in the [next section](#access-through-an-https-reverse-proxy). Otherwise console sign-in returns 403.
4. Register a test instance on one node and read it from another. Stop a node and verify that clients can still discover the instance through the remaining nodes. A database outage may cause every node sharing that database to fail readiness checks at once. Follow the [recovery guide](recovery.en.md).

## Access through an HTTPS reverse proxy

When a proxy terminates HTTPS, Orbit receives an HTTP request from the proxy's IP. Orbit uses `X-Forwarded-Proto` and `X-Forwarded-For` only from registered proxies. It needs them to check the browser origin, set the Secure attribute on the cookie, and limit sign-in attempts per actual client. In this example, nginx and Orbit run on the same host.

```bash
export ASPNETCORE_URLS=http://127.0.0.1:8848
export Orbit__AllowRemote=true
export Orbit__AdminToken="${ORBIT_ADMIN_TOKEN:?missing admin password}"
export Orbit__TrustedProxies=127.0.0.1
```

```nginx
server {
    listen 443 ssl;
    server_name orbit.example.com;
    ssl_certificate     /etc/nginx/tls/orbit.crt;
    ssl_certificate_key /etc/nginx/tls/orbit.key;

    location / {
        proxy_pass http://127.0.0.1:8848;
        proxy_http_version 1.1;
        proxy_set_header Host $http_host;
        proxy_set_header X-Forwarded-For $remote_addr;
        proxy_set_header X-Forwarded-Proto $scheme;
        proxy_set_header Connection "";
        proxy_buffering off;
    }
}
```

- **Register only the proxies.** Set `Orbit__TrustedProxies` to the peer addresses that Orbit sees. Separate multiple IPs or CIDR ranges with commas. Any program that can connect from these addresses can claim any client IP, so never list an office network or your whole internal network. In container deployments, the peer is usually the bridge gateway or the proxy container's subnet. Clients should also not be able to reach the Orbit port without going through the proxy.
- **The proxy must overwrite or append the headers.** Passing through a client's own `X-Forwarded-For` defeats the sign-in limit. With several proxies, register each one. Inner proxies append to `X-Forwarded-For` and keep the outer `X-Forwarded-Proto`.
- **Pass Host unchanged.** Include the port when it is not the default. In nginx, use `$http_host`. Orbit does not read `X-Forwarded-Host`.
- **Verify the result.** Sign in with a browser, publish a test configuration, and confirm in the developer tools that the cookie is Secure. If sign-in reports "The browser used HTTPS but the server received HTTP", check the registered address and `X-Forwarded-Proto`.

## Keep working during a database outage

With PostgreSQL, MySQL, or SQL Server, each node keeps its cluster's configuration and registered instances in memory. If the database is unreachable or does not respond within 3 seconds, the node works from memory. Applications can restart and still get their configuration, register themselves, and find other services. Once the database is back, the node uses it again.

| Request | During the outage |
| --- | --- |
| Read one configuration | Returns the content in the copy. Canary rules still apply. The `X-Orbit-Captured-At` header gives the time of the last check |
| Read a configuration that is not in the copy | Returns 503 instead of 404, so applications do not conclude that it was deleted |
| Register, renew, change, or deregister an ephemeral instance | Works as usual. The result goes to the other nodes at once and is written to the database after recovery |
| Look up services and instances | Works as usual and includes instances registered during the outage. Instances that stop renewing are still removed when their lease ends |
| Service subscriptions | Connections stay open and keep delivering instance changes. New connections are accepted |
| Configuration watches | Existing connections stay open. New ones return 503. The SDK keeps the content it has and connects again after recovery. A node's copy may be older than what the SDK already received, so it cannot be used for change notifications |
| Requests from existing accounts | Checked against the accounts and grants in the copy. A password that is not in the copy gets 503 |
| Publishing configuration, changing persistent instances, and everything else in the console | Returns 503. Wait until the database is back |

### The copy of configuration and accounts

- **The copy is used for up to 30 minutes.** Change this with `Orbit__OutageReadMinutes`, or set it to 0 to turn off everything in this section. A restarted node loses its copy and cannot start until the database is back, so do not restart working nodes during an outage.
- **The copy can be out of date.** Nodes check configuration and accounts every 3 seconds, so content published just before the outage may be missing. Access that was just revoked can also keep working until the outage ends. If revocation must take effect immediately, turn the feature off.
- **The copy uses memory.** If the total content exceeds `Orbit__OutageCacheMb` (64 by default), the node does not keep the excess. The log reports how many configurations are affected, and `orbit_outage_copy_omitted` rises above 0.
- **Use `/health/read` to route traffic.** `/health` returns 503 during an outage, which removes nodes that can still work. For liveness, use `/health/live`. It does not use the database, so an outage does not restart your nodes.

When an SDK receives a copied configuration, it asks the other nodes first and uses the copy only if no node has current content. In C#, `ConfigSnapshot.CapturedAt` tells you whether the content came from a copy.

### How nodes stay consistent

Without the database to coordinate them, nodes send instance changes directly to each other. They must therefore be able to reach each other at the address set in [`Orbit__PeerAddress`](settings.en.md#listening-addresses-and-clusters).

- **Nodes use memory only when none of them can reach the database.** If a single node loses the database, it answers registrations and lookups with 503, and the SDKs switch to another node.
- **A node must reach a majority and have all their registrations.** With three nodes, one can be stopped or cut off. If two nodes lose contact with each other but both reach the third, the third one continues alone. In a cluster of two nodes, both return 503 after losing contact rather than register different instances. This does not apply to a cluster with a single node. A node that shuts down normally tells the others first and no longer counts.
- **An isolated node soon stops answering.** After a few seconds without messages from the others, it returns 503 for registrations and lookups. It catches up by itself once it is connected again.
- **Working instances are not removed by mistake.** A node that cannot be sure it received every heartbeat removes nothing.
- **Messages are signed.** The key comes from session identifiers that each node generates at random when it starts and stores in the database, so other programs cannot forge messages. The content is not encrypted. If traffic between nodes crosses an untrusted network, set `Orbit__PeerAddress` to an HTTPS address.

Each node checks every 30 seconds whether it can reach the others. If it cannot, the console shows the alert "Some nodes cannot be reached directly", and the log gives the address and the reason. Fix this before you go live. Otherwise registration may stop during a database outage.

To turn this off, set `Orbit__OutageServices` to `false`. Only configuration reads then work during an outage, and applications keep the instance list they have. The outage does not count towards instance leases, so service lists do not suddenly turn empty after recovery.

## Inspect nodes and alerts

```bash
base=http://127.0.0.1:8848
orbit_admin() { curl -fsS --max-time 5 -H "Authorization: Bearer $ORBIT_ADMIN_TOKEN" "$@"; }
curl -fsS --max-time 5 "$base/health"
orbit_admin "$base/api/v1/identity"
orbit_admin "$base/api/v1/alerts"
orbit_admin "$base/metrics"
```

The public `/health` endpoint checks the most recent renewal, whether this process still owns its session, and whether its lease is valid according to the database clock. Storage checks have a two-second cancellation budget. The driver determines when connection or lock waits actually stop. The `orbit_ready` metric reports the freshness of the process’s last renewal without issuing another query. If the two results briefly disagree, rely on the readiness endpoint.

### Active health checks for persistent instances

Assume the registration is `public / DEFAULT_GROUP / orders`, the zone is `east`, and the endpoint is `127.0.0.1:9080`. Set the following variables only on the node responsible for this endpoint, before starting it. Verify that the application serves the specified health path first.

```bash
export Orbit__HealthChecks__0__Service=orders
export Orbit__HealthChecks__0__Zone=east
export Orbit__HealthChecks__0__Ip=127.0.0.1
export Orbit__HealthChecks__0__Port=9080
export Orbit__HealthChecks__0__Path=/ready
export Orbit__HealthChecks__0__IntervalMs=5000
export Orbit__HealthChecks__0__TimeoutMs=1500
export Orbit__HealthChecks__0__Failures=3
export Orbit__HealthChecks__0__Successes=2
```

Only registered, enabled, persistent instances participate. HTTP 2xx counts as success. Orbit does not follow redirects. For programs without an HTTP endpoint, [check a TCP port or sign in to MySQL](settings.en.md#active-health-checks-for-persistent-instances). After three consecutive failures the health flag changes to false, and queries with `availableOnly=true` exclude the instance. Two consecutive successes restore it. The audit log records `instance.unhealthy` and `instance.recovered` with actor `system:health`. Client heartbeats maintain ephemeral instances. If only one node has a target configured, nobody checks it after that node stops. Configure the same target on at least two nodes.

### Prometheus and request tracing

Copy [orbit.rules.yml](../deploy/prometheus/orbit.rules.yml) into the Prometheus rules directory. Merge these sections into your existing configuration. This example runs the scraper on the same host as Orbit and supplies the administrator password through a restricted file. For remote scraping, use the actual HTTPS address. Restrict access to the file because the password can also be used to modify application data.

```yaml
rule_files:
  - /etc/prometheus/rules/orbit.rules.yml
scrape_configs:
  - job_name: orbit
    scrape_interval: 15s
    authorization:
      type: Bearer
      credentials_file: /etc/prometheus/secrets/orbit
    static_configs:
      - targets: ["127.0.0.1:8848", "127.0.0.1:8849"]
```

| Question | How to investigate |
| --- | --- |
| Is the database connection slow, or is the whole transaction slow? | Compare the `orbit_connection_seconds` and `orbit_database_seconds` histograms. Connection time includes opening the connection and waiting for the pool |
| Are releases conflicting or requests failing? | Apply `rate` to `orbit_conflicts_total`, `orbit_server_errors_total`, and `orbit_requests_total` |
| Are node renewals, probes, or snapshots failing? | Check `orbit_renewal_failures_total`, `orbit_probe_failure_total`, `orbit_backup_failure_total`, and `orbit_alerts` |
| Is someone repeatedly trying to sign in? | Apply `rate` to `orbit_login_failures_total`. The `登录失败` log entry records the source address. It omits the username, because a password may have been typed there by mistake |
| Can applications register during a database outage? | `orbit_unreachable_peers` should normally be 0. A higher value means that some nodes cannot be reached. During an outage, `orbit_outage_registry_serving` is 1 while the node registers instances in memory, and `orbit_outage_registry_unsaved` is the number of instances waiting to be written back. `orbit_outage_registry_rejected_total` counts changes that could not be written back. Applications register again in that case |
| Are configuration reads being served from the copy? | Check `orbit_outage_reads_total` and the `outage` alert. `orbit_outage_copy_age_seconds` is the time since the last check and is normally only a few seconds |
| How many reads are served from node memory? | Compare the `rate` of `orbit_read_cache_hits_total` with `orbit_read_cache_misses_total`. `orbit_read_cache_items` and `orbit_read_cache_bytes` show how many items are kept and roughly how much memory they use |
| Do applications crash? | `orbit_instance_disconnects_total` counts instances [removed after a disconnect](discovery.en.md#remove-an-instance-right-after-a-crash), and `orbit_instance_connections` is the number of open instance connections. Only applications that enable removal on disconnect are counted |
| Are pushes timely? | Compute quantiles from the `orbit_push_seconds` histogram. See [Push monitoring](#push-monitoring) |
| Do pushes arrive? | Compare the `rate` of `orbit_push_failures_total` with `orbit_pushes_total` |
| How many clients are connected? | `orbit_push_connections`. Check load balancing when nodes differ widely |
| How long do long polls wait? | `orbit_watch_seconds` includes normal waiting without changes, so it does not show how fast pushes are |

### Push monitoring

These metrics carry a `kind` label, either `config` for configuration or `service` for service instances.

| Metric | Meaning |
| --- | --- |
| `orbit_push_connections` | Open push connections and long polls that are waiting |
| `orbit_pushes_total` | Pushes written, including the first content after connecting but not heartbeats |
| `orbit_push_failures_total` | Pushes that timed out or were cut off before they were fully written. Clients receive the latest content after reconnecting |
| `orbit_push_bytes_total` | Bytes written on push connections, excluding long polls and heartbeats |
| `orbit_push_seconds` | Time from committing a change to writing the push |

These queries return the P95 latency and the failure ratio for each kind.

```promql
histogram_quantile(0.95, sum by (kind, le) (rate(orbit_push_seconds_bucket[5m])))
sum by (kind) (rate(orbit_push_failures_total[5m])) / sum by (kind) (rate(orbit_pushes_total[5m]) + rate(orbit_push_failures_total[5m]))
```

- **Timing starts at the commit.** Changes committed on other nodes count too. The time comes from the database clock, so clock differences between nodes do not matter. For lost instances, it starts when the lease runs out.
- **Timing ends when the node writes the push.** It excludes the network and the time the client needs to process and apply the change.
- **Expect less than half a second.** Other nodes check for changes every 0.4 seconds. Clients that subscribe to very large services without incremental updates receive changes merged over up to 5 seconds, which adds to the latency.
- **The first content does not count towards latency.** A long poll returns changes made between two requests immediately, and those do not count either.

The sample rules cover scrape failures, renewal problems, persistent alerts, database latency, push failures, and push latency. Adjust thresholds to your environment and configure receivers and routes in Alertmanager. Alerts and counters live in process memory and reset on restart. Use the monitoring system to retain long-term trends.

Requests support W3C `traceparent`. Responses include `X-Trace-Id`. Set `Logging__LogLevel__Orbit.Http.RequestBoundary` to `Debug` to log trace IDs, route templates, status codes, duration, accounts, and source IPs. You can also [turn it on without a restart](#change-settings-without-a-restart). For database child spans, subscribe your .NET tracing collector to the `Orbit` ActivitySource. Provide your own trace storage.

## Limit the traffic of a node

When one application queries in a loop, or many clients reconnect at once, requests can fill a node and affect other applications. Each node can have [traffic limits](settings.en.md#traffic-limits). By default, there are none.

1. **Count first.** Set `Orbit__Limits__Mode=Observe` together with the limits. Nothing is rejected yet. Twice the actual peak is a reasonable starting point. `orbit_push_connections` shows the number of push connections, and the [performance tests](performance.en.md) show what one machine can handle.
2. **Watch.** Run for a few days, including a release and a node restart. `orbit_limited_total{action="observed"}` should not grow during normal operation. If it does, raise the matching limit.
3. **Then reject.** Change to `Orbit__Limits__Mode=Enforce` and restart the nodes one by one. All three steps also work [without a restart](#change-settings-without-a-restart).

Requests over a limit return 429 with the code `rate_limited`, and the `Retry-After` header suggests how many seconds to wait. They are not executed, so every SDK switches to another node at once. If all nodes reject, subscriptions and renewals retry in the background, and a single call reports 429 to the application.

- **Heartbeats and deregistration are never limited.** A busy node therefore does not lose instances by mistake, and applications can still shut down cleanly.
- **Leave headroom.** When a node stops, its connections and requests move to the others. With three nodes, set each limit to at least 1.5 times the normal value.
- **Source IP.** Behind a load balancer, first [register the trusted proxy](#access-through-an-https-reverse-proxy). Otherwise all applications count as one source. Containers that use address translation also share one source IP.

The `kind` label of `orbit_limited_total` names the limit that was exceeded, and `action` is `observed` (counted only) or `rejected`. Every 30 seconds, the node writes one warning with the number of requests over a limit and the main source. The console shows a node alert while requests are being rejected.

| `kind` | Limit |
| --- | --- |
| `reads`, `registrations`, `management` | Requests per second of the three kinds |
| `ip_requests` | `RequestsPerIpPerSecond` |
| `connections`, `ip_connections` | `Connections` and `ConnectionsPerIp` |

## Change settings without a restart

Turning on debug logs during an investigation, or limiting traffic during a spike, does not require a node restart. Available from 0.0.7, for administrators only. Open **Cluster nodes** in the console and click **Runtime settings**, or run the commands below.

| Field | What you can change |
| --- | --- |
| `logLevels` | Level of each log category: `Debug`, `Information`, `Warning`, or `Error`. The category `Orbit` covers this program, `Default` covers everything |
| `logMinutes` | Minutes until the log levels return to the startup setting. Recommended, because debug logs grow quickly |
| `limits` | [Traffic limits](#limit-the-traffic-of-a-node). Replaces the startup limits as a whole |
| `disconnectGraceMs` | Delay before [removing an instance after its connection drops](discovery.en.md#remove-an-instance-right-after-a-crash). 0 keeps such instances. Use the same value on all nodes |
| `healthChecks` | `false` pauses the [health checks of persistent instances](#active-health-checks-for-persistent-instances). Instances keep their current state |
| `readCache` | `false` stops answering reads from memory, so everything is read from the database |

Turn on debug logs on one node for 30 minutes:

```bash
orbit_admin -X PUT -H 'Content-Type: application/json' \
  -d '{"nodeId":"orders-02","logLevels":{"Orbit":"Debug"},"logMinutes":30}' "$base/api/v1/runtime-settings"
```

Debug logs contain one line per request with the trace ID, route, status, duration, account, and source IP. They never contain bodies, query parameters, or passwords.

Limit the traffic of all nodes at once by leaving out `nodeId`:

```bash
orbit_admin -X PUT -H 'Content-Type: application/json' \
  -d '{"limits":{"mode":"Enforce","readsPerSecond":2000,"connectionsPerIp":200}}' "$base/api/v1/runtime-settings"
```

Check whether each node applies the settings, and restore the startup settings:

```bash
orbit_admin "$base/api/v1/runtime-settings"
orbit_admin -X DELETE "$base/api/v1/runtime-settings?nodeId=orders-02"
orbit_admin -X DELETE "$base/api/v1/runtime-settings"
```

- **Takes effect within seconds.** A node receives the change on its next renewal, after about 2 seconds by default. `applied` is `true` once it is in effect, and empty if the node is offline or older than 0.0.7.
- **Replaces everything in the same scope.** Each save replaces all settings of that scope, and everything you leave out returns to the startup setting. To change one item, read first and submit the others with it. The console does this for you.
- **A single node takes precedence.** If the same item is set for all nodes and for one node, that node uses its own value.
- **Survives a restart.** The settings are stored in the database, and a node reads them before it accepts requests. Put values you want to keep permanently into the startup settings.
- **Mistakes can be undone.** Requests that change or restore runtime settings are exempt from the traffic limits.
- **More specific log categories win.** If the startup settings contain a level for `Orbit.Http.RequestBoundary`, changing `Orbit` does not affect it.
- **No changes during a database outage.** Settings already in effect stay in effect.

Changes and resets are audited as `runtime.change` and `runtime.reset`. The `Trace` level may write raw data from connections, so it is only available as a startup setting. Other settings, such as the database connection, listening addresses, leases, and keys, still require a restart.

## Move long-lived connections

Subscriptions between applications and Orbit are long-lived connections that do not change nodes by themselves. If you simply stop a node, they all break at once, and the clients reconnect to other nodes within a few seconds. The restarted node then stays idle for a long time. Starting with 0.0.7, there are three ways to avoid this.

**Move them automatically on shutdown.** Set `Orbit__DrainSeconds`, for example to 15. After a stop signal, the node keeps listening, its readiness checks return 503, and it asks its clients in batches to use another node. It exits when the time is up. This also gives a load balancer time to notice that the node is no longer ready, so choose a value longer than its check interval multiplied by its failure count. Whatever stops the process must wait at least 10 seconds longer than that, for example with `stop_grace_period` in Docker Compose or `terminationGracePeriodSeconds` in Kubernetes.

**Move them by hand before maintenance.** Click **Move connections** in **Cluster nodes** of the console, or run the following command. The node starts within a few seconds and accepts no new long-lived connections, while ordinary requests are still served. Stop the node once its stream count reaches 0. It accepts connections again after a restart. To cancel, set `draining` to `false`.

```bash
orbit_admin -H 'Content-Type: application/json' \
  -d '{"nodeId":"orders-02","draining":true}' "$base/api/v1/nodes/drain"
```

**Balance the number of connections.** After you restart nodes one by one, the last one has almost no connections. Click **Balance connections**, or run the following command. Nodes with more connections than average ask the surplus clients to use another node.

```bash
orbit_admin -H 'Content-Type: application/json' -d '{}' "$base/api/v1/nodes/balance"
```

- About 500 connections move per second, so that the other nodes do not have to handle a large burst. If the shutdown time is too short for that, the node moves them faster.
- Clients need several node addresses, or a load balancer. A client with a single node address cannot move and retries until the node is back.
- OrbitHub.Client 0.0.3 and the other SDKs of the same release reconnect within 0.2 seconds. Older versions do not know the notice. The server disconnects them after about 1 second, and they reconnect as after any disconnect. In both cases they keep the known instances and miss no change.
- Long polls do not move. They end by themselves within 30 seconds, and the next request goes to another node.
- A node cannot move its connections out if no other node is online. The request returns 409 with `node_not_movable`. If all other nodes go offline in the meantime, the node accepts connections again for the time being.
- The metric `orbit_draining` is 1 while connections are moving out, and `orbit_push_connections` shows how many remain.

## Set the database connection pool
By default, the PostgreSQL and MySQL drivers let each Orbit node open up to 100 connections. PostgreSQL accepts only 100 in total by default, and MySQL accepts 151. With more nodes or a burst of requests, the database rejects new connections and requests return 503 with `storage_unavailable`. If heartbeats keep failing for longer than the instance expiry time, the instances are removed.

Limit the connections of each node with `Maximum Pool Size` at the end of the connection string. Keep the total of all nodes below the database limit, and leave room for backups, monitoring, and manual sessions. For example, use 30 per node when three nodes share a PostgreSQL server with default settings.

```text
Host=db.example.internal;Port=5432;Database=orbit;Username=orbit;Password=...;Maximum Pool Size=30
```

When all connections are in use, further requests wait inside the node, so a smaller pool usually does not reduce throughput. In the [benchmark](performance.en.md#benchmark-with-thousands-of-instances), one node handled 5000 instances with only 20 connections. If `orbit_connection_seconds` keeps rising, raise the pool and the database limit together.

## Fail over the database automatically

All Orbit nodes share one database. While it is down, nodes [keep working from memory](#keep-working-during-a-database-outage) for up to 30 minutes by default, but nobody can release configuration. More Orbit nodes do not prevent this. In production, the database needs automatic failover.

Each database needs its own setup. The one below is for PostgreSQL and was [tested](performance.en.md#power-loss-and-network-partitions) with PostgreSQL 16. For the others, see [MySQL](#fail-over-mysql) and [SQL Server](#fail-over-sql-server).

1. Run two PostgreSQL servers under [Patroni](https://patroni.readthedocs.io/) with `synchronous_mode` enabled, so a failover does not lose acknowledged writes.
2. Run three etcd members in three locations. With only two datacenters, put the third member somewhere else. Otherwise, if the datacenter with two members is cut off, the other one cannot elect a primary.
3. Run HAProxy next to each Orbit node to find the current primary. Orbit connects only to its local HAProxy.

Every 2 seconds, HAProxy asks Patroni on port 8008 which server is the primary. After a failover it closes the connections to the old primary at once.

```text
defaults
  mode tcp
  timeout connect 3s
  timeout check 2s
  timeout client 30m
  timeout server 30m

listen orbit-database
  bind 127.0.0.1:5000
  option httpchk GET /primary
  http-check expect status 200
  default-server inter 2s fall 2 rise 1 on-marked-down shutdown-sessions
  server db1 10.0.1.10:5432 check port 8008
  server db2 10.0.2.10:5432 check port 8008
```

Point the Orbit connection string at HAProxy and shorten the connection timeout.

```text
Host=127.0.0.1;Port=5000;Database=orbit;Username=orbit;Password=...;Maximum Pool Size=30;Timeout=3;Tcp Keepalive=true;Tcp Keepalive Time=5;Tcp Keepalive Interval=2
```

By default, Patroni replaces a lost primary after about 30 seconds. The test used `ttl: 20`, `loop_wait: 5`, and `retry_timeout: 5`, and writes resumed after about 23 seconds. Shorter values make an unnecessary failover more likely when the network is unstable.

Do not rely on `Host=db1,db2;Target Session Attributes=primary` in the connection string alone. It does fail over, but if the old primary lost power and does not respond, the driver keeps trying to connect to it. Until that server is back, requests stall every few seconds to every half minute. Each stall lasts about 15 seconds by default, or about 3 seconds with `Timeout=3`.

### Fail over MySQL

The setup below was [tested](performance.en.md#mysql-and-sql-server-failover) with MySQL 8.4. Writes resumed about 22 seconds after the primary lost power.

1. Run three MySQL servers as an [InnoDB Cluster](https://dev.mysql.com/doc/mysql-shell/8.4/en/mysql-innodb-cluster.html) in the default single-primary mode.
2. Choose the XCOM communication stack when you create the cluster, and open port 33061 between the three servers. With the default stack, the cluster may fail to elect a new primary when the old one stops responding. In the test it had not recovered after 60 seconds.
3. Run [MySQL Router](https://dev.mysql.com/doc/mysql-router/8.4/en/) next to each Orbit node. Its version must not be older than the database. Router 8.0 cannot find an 8.4 primary.

```js
// Create the cluster in MySQL Shell
dba.createCluster('orbit', { communicationStack: 'XCOM' })
```

```bash
mysqlrouter --bootstrap root@db1.example.internal:3306 --directory /opt/orbit-router --user mysqlrouter
```

Connect Orbit to the read-write port of the router and shorten the connection timeout.

```text
Server=127.0.0.1;Port=6446;Database=orbit;User ID=orbit;Password=...;Maximum Pool Size=30;Connection Timeout=3;Keepalive=5
```

Do not use HAProxy to ask each server whether it is the primary. A primary that stopped responding still believes it is the primary for about a second after it comes back, and applications read old configuration. The router checks the state of the whole cluster, and the same test never read old configuration through it.

A planned change of primary takes less than a second at best. The old primary waits for running writes to finish, so everything pauses for about 15 seconds if some writes happen to wait for each other. Frequent releases make this more likely. A smaller `innodb_lock_wait_timeout` on the database shortens this. With 10, the pause was about 10 seconds.

### Fail over SQL Server

Orbit was [tested](performance.en.md#mysql-and-sql-server-failover) with Pacemaker failing over synchronous-commit Always On replicas of SQL Server 2022. Writes resumed about 12 seconds after the primary lost power and 2 to 3 seconds after a planned change of primary, and no confirmed write was lost. The test used its own resource script, not `mssql-server-ha` from Microsoft. Windows Server Failover Clustering was not tested. Rehearse your own setup before going live, and check these points:

- **Turn on fencing.** When the primary stops responding, the cluster manager must force it off before promoting a replica. Otherwise two servers may act as the primary at the same time.
- **Let at least three servers vote.** With only two database servers, add a configuration-only replica.
- **Use synchronous commit.** Failing over to an asynchronous-commit replica loses the last few writes.
- **Promote only a synchronized replica.** Promote it only when `is_failover_ready` is 1. Forcing a failover to a replica that is not synchronized loses data.
- **Let the cluster manager decide which server is the primary.** The old primary still believes it is the primary when it comes back. Demote it and resume synchronization before Orbit may connect to it.
- **Shorten the connection timeout.** Set `Connect Timeout=3` in the connection string.

### Distance between Orbit nodes and the database

On PostgreSQL, a heartbeat or registration takes 2 round trips between Orbit and the database, and a release takes 3. Other databases need more. Keep the nodes in the same region as the primary. With a 31-millisecond round trip, a heartbeat takes 0.1 to 0.2 seconds, and registering 100 instances at once takes about 0.5 seconds. The [measurements](performance.en.md#distance-between-nodes-and-the-database) list the results for different distances. If your cities are far apart, a separate cluster in each city works better.

## Retire nodes and adjust leases

Before retiring a node, [move its long-lived connections](#move-long-lived-connections), remove it from the load balancer, and shut it down gracefully once its requests have finished. After an unexpected stop, wait for the node’s own `NodeTimeoutMs` to elapse. As an administrator, retire the offline member in **Cluster nodes** or run the following command. A 204 response means the record was removed. A 409 means the node is still online. Retirement preserves audit history and allows a future process with the same name to rejoin.

A crashed node can restart under its own name at once, without being retired. The new process waits for the old lease to expire and then takes over, within about 10 seconds by default. Until then it does not listen on its port, so readiness checks fail. A log entry saying that the previous run did not exit cleanly (`上次运行没有正常退出`) is expected.

```bash
orbit_admin -X DELETE "$base/api/v1/nodes?nodeId=orders-02"
```

Changing service instance leases requires a maintenance window. Stop all server nodes in the target cluster and prevent the old processes from restarting automatically. Confirm that ephemeral instances can register again. Run the maintenance command once against the same database and cluster.

```bash
export Orbit__UnhealthyAfterMs=20000 Orbit__ExpireAfterMs=45000
Orbit__Recovery__Action=lease dotnet Orbit.dll
```

The command refuses to proceed while any node in the cluster remains online. When the policy changes, it clears old node sessions and ephemeral instances, preserves persistent instances, and records `cluster.lease`. Apply identical settings to every node before starting them again.

## Troubleshoot by symptom

This table covers server nodes. For application, configuration, and sign-in problems, see [Troubleshooting](troubleshooting.en.md).

| Symptom | Check first | Action |
| --- | --- | --- |
| Startup logs repeat that the database cannot be reached (`暂时无法连接数据库`) | Whether the database is running, its address and port, and the firewall. For SQL Server, also check the database name | Startup continues once the database is ready. The process exits after about one minute, so correct the cause and start it again |
| Node exits during startup | Database account, password, and certificate, a node name already used by a running node, runtime mode, column types, migration version, standby role | Locate the conflicting node or verify the schema version. Avoid dropping tables manually. Promote a standby using the documented procedure |
| 401 or 403 | Account validity, target cluster, namespace, resource grants, request origin | Verify the signed-in identity and grant version. For an application, check its username and password |
| 409 | `expectedRevision`, `expectedState`, approval or canary state, target cluster release policy | Read and compare the current state before resubmitting. Bulk imports without a revision can only create keys |
| Unhealthy instances of a service are still returned | Whether `protected` is true in the response, and the [protection threshold](api.en.md#protection-threshold) of the service | Find out why the instances turned unhealthy together. If they really are down, disable them or set the threshold to 0 |
| Readiness returns 503 | Primary database reads and writes, [connection limit](#set-the-database-connection-pool), node clock, session replacement | Stop routing traffic to the affected node. After recovery, check its identity and verify reads and writes |
| A healthy instance cannot be discovered | Namespace, group, zone, grants, enabled flag, weight | Compare results with and without `availableOnly`. A healthy instance with weight 0 cannot receive traffic |
| A new deployment cannot read history | Missing old keys in the keyring, changed cluster ID | Restore the old keys and retry. Test rotation on an isolated copy using the [release guide](releases.en.md) first |

Each configuration key retains its 30 most recent changes. A deletion marker counts as one change. Orbit removes audit records older than 30 days for the target cluster. Release requests have no automatic archival policy, so monitor that table’s size separately. Arrange long-term archives for history and audit events beyond the retention limits.
