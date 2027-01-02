# Troubleshooting

[简体中文](troubleshooting.md) · **English**

[Operations guide](operations.en.md) · [Error codes](errors.en.md) · [Server settings](settings.en.md) · [Core concepts](concepts.en.md)

Find the section that matches what you see. Each one explains how to confirm the cause and then what to do. The commands assume that the server is at `http://127.0.0.1:8848`. First set the username and password in the same terminal:

```bash
auth="username:password"
```

The administrator is `admin`. To find its password, see [Forgotten administrator password](#forgotten-administrator-password).

## Start with three checks

```bash
base=http://127.0.0.1:8848
curl -sS -w '\n%{http_code}\n' "$base/health/live"
curl -sS -w '\n%{http_code}\n' "$base/health"
curl -sS -w '\n%{http_code}\n' "$base/health/read"
```

| `/health/live` | `/health` | `/health/read` | Meaning |
| --- | --- | --- | --- |
| 200 | 200 | 200 | The server works. Check addresses, namespaces, and permissions next |
| 200 | 503 | 200, `DEGRADED` | The database is unavailable and the node is [working from memory](operations.en.md#keep-working-during-a-database-outage). Restore the database first |
| 200 | 503 | 503 | The database is unavailable and there is no usable copy, or the node has not finished starting |
| No connection | No connection | No connection | The process is not running, or the address, port, or firewall is wrong. Read the server log |

When the API returns an error, the `code` field gives the reason. Look it up in [Error codes](errors.en.md).

## The server does not start

The first exception in the log is the cause. Server messages are in Chinese.

| Message in the log | What to do |
| --- | --- |
| `监听地址不符合要求` | By default, Orbit only listens on the local machine. To serve others, set `Orbit__AllowRemote=true` |
| `使用外部数据库时必须设置 Orbit__AdminToken` | An external database requires `Orbit__AdminToken`. Set a random password of at least 24 characters, for example from `openssl rand -hex 32`, and use the same value on all nodes of the cluster |
| `Orbit__AllowAnonymous=true 只能用于本机访问` | A server without authentication cannot accept remote connections. Remove `Orbit__AllowAnonymous` and use accounts |
| `同一集群内已有同名在线节点` | Another node with this name is online. Change `Orbit__NodeId` or stop the other node |
| `上次运行没有正常退出` | Not a failure. The node waits for its old lease to expire and then continues, after 10 seconds at most |
| `server.lock` is used by another process | Another process uses the same SQLite directory. Stop it, or use a different directory |
| `请设置 Orbit__ConnectionString` | An external database needs a connection string |
| `入群时检测到租约策略发生变化` | Lease times must be the same across the cluster. Compare `Orbit__UnhealthyAfterMs` and `Orbit__ExpireAfterMs` on all nodes |
| `缺少配置正文密钥` or `已有加密配置` | The database contains encrypted configuration. Provide the original `Orbit__ConfigKeys` |
| `数据库版本高于当前服务` | A newer version has upgraded the database, and an older one cannot open it. Go back to the newer version |
| Repeated messages that the database cannot be reached | Orbit continues once the database is ready and exits after about a minute without a connection. When Orbit runs in a container, the database address cannot be `127.0.0.1`. See [Docker with an external database](deployment.en.md#docker-with-an-external-database) |
| Other errors from the database | See [SQLite](sqlite.en.md#common-problems), [PostgreSQL](postgresql.en.md#common-problems), [MySQL](mysql.en.md#common-problems), or [SQL Server](sqlserver.en.md) |

## Sign-in and permissions

**401.** The request has no username and password, or they are wrong, the password was revoked, or the account is disabled. The `detail` field in the response tells you whether they were missing or not accepted. The username and password must belong to the same account. Changing an account ends its existing sessions at once. Sign in again.

**All applications get 401 after an upgrade.** Authentication is on by default since 0.0.3. See the [upgrade notes](upgrade.en.md#003).

**403.** Look at `code` in the response:

| `code` | What to do |
| --- | --- |
| `permission_denied` | The account has no access to this resource. Check the namespace, group, and read or write permission in [Define grants](identity.en.md#define-grants) |
| `local_access_only` | The server only accepts local requests. Set `Orbit__AllowRemote` |
| `proxy_not_trusted` | The request came through an HTTPS proxy that is not [registered as trusted](operations.en.md#access-through-an-https-reverse-proxy) |
| `cross_site_request` | The request came from another site or used a cookie to call the API. Programs should use a username and password |

**The console keeps asking you to sign in.** The load balancer sends your requests to different nodes, and each node has its own sign-in keys. Share `Orbit__KeyDirectory` between nodes or turn on session affinity.

### Forgotten administrator password

If you set `Orbit__AdminToken`, its value is the password. Otherwise it is in the `admin-password` file in the data directory: `src/Orbit/data/admin-password` when you run from source, or `/var/lib/orbit/data/admin-password` in the container. To change it, delete the file and restart. The new password appears in the startup log.

## Service discovery

List all instances, then only the available ones. The difference is the cause:

```bash
curl -sS -u "$auth" "$base/api/v1/services/instances?service=orders"
curl -sS -u "$auth" "$base/api/v1/services/instances?service=orders&availableOnly=true"
```

| Symptom | Cause and action |
| --- | --- |
| Both are empty | The namespace or group differs, or the application did not register. Read the application log and look through the namespaces in the console |
| Only the first has results | The instance is disabled, unhealthy, or has a weight of 0. Look at `enabled`, `healthy`, and `weight` |
| The instance is listed but cannot be reached | Other machines cannot reach the registered address. See below |
| Unhealthy instances are still returned | `protected` is true in the response, which means the [protection threshold](discovery.en.md#protect-the-remaining-instances-from-overload) is active |
| An instance keeps going up and down | Renewals are unreliable. Check the network, long pauses in the application, and 503 responses from the server |

**The registered address is `127.0.0.1`.** Without an explicit IP, the SDK registers the address that the machine uses to reach Orbit. Change `Endpoints` to an address that other machines can reach, or set `ip` when you register. The application must also listen on an external interface, not only on `localhost`.

**An application takes a while to appear after a restart.** It was killed and could not deregister. The SDK waits for the old lease to expire before it registers again, for up to about 30 seconds. A normal exit has no such delay, and [removal on disconnect](discovery.en.md#remove-an-instance-right-after-a-crash) shortens it to a few seconds.

**An instance is not removed right after a crash.** Check that the application enables removal on disconnect, and look for a warning about the connection of the instance in its log. The instance stays until its lease expires after a power or network failure, or when many connections of the same node close at once.

## Configuration

Check what the server returns before you look at the application:

```bash
curl -sS -u "$auth" "$base/api/v1/configs?key=orders.json"
```

**The server returns 404.** Check the key, namespace, and group. Keys are case-sensitive.

**The server has the new content but the application does not.** Check these in order:

1. Is a canary release in progress? An application without `ClientId` and `Labels` only reads the published version and is updated after the full release.
2. Does the .NET application use `IOptionsMonitor<T>` or `IOptionsSnapshot<T>`? `IOptions<T>` does not change after the first read.
3. Does the application log contain parsing errors? If a value has the wrong type, the application keeps the previous one.
4. Is the application listed under subscribers in the console? If not, it is not watching or is connected to a different server.

**A canary does not reach the machines you expect.** If the configuration has several canaries, check whether one with a [higher priority](releases.en.md#run-several-canaries-at-once) includes them first. The client ID decides who is included in a percentage, and small groups can differ from the exact percentage. To choose exactly, [target IPs or labels](releases.en.md#target-ips-or-labels). Behind a proxy, correct IPs depend on the [trusted proxy setting](operations.en.md#access-through-an-https-reverse-proxy).

**Publishing returns 409.** `config_changed` means that someone else changed it first. Read it again before you submit. `approval_required` means that approval is on and you need to submit a [release request](releases.en.md#revision-and-approval-rules).

**The application fails to start because a configuration does not exist.** `AddConfig` requires it by default. Publish it first or pass `optional: true`.

**A value is set both in an environment variable and in Orbit.** The source added last wins, so Orbit takes priority by default. To let environment variables win, call `builder.Configuration.AddEnvironmentVariables()` again after `AddConfig`.

## Slow requests or 503

| Possible cause | How to confirm | What to do |
| --- | --- | --- |
| Not enough database connections | `orbit_connection_seconds` in `/metrics` rises, and the log shows connection timeouts | [Adjust the pool](operations.en.md#set-the-database-connection-pool) or raise the connection limit of the database |
| A slow database | `orbit_database_seconds` rises | Check the load, disks, and lock waits of the database |
| Nodes far from the database | Registration and publishing are slow although the database itself is fast | Move nodes to the region of the primary. See [Distance between Orbit nodes and the database](operations.en.md#distance-between-orbit-nodes-and-the-database) |
| Queued SQLite writes | There are several thousand instances, and publishing and registration are slow while reads are fast | [Move to an external database](databases.en.md#move-to-another-database) |
| A proxy buffers responses | Subscriptions work with a direct connection to a node but receive no updates through the proxy | Turn off response buffering and set the idle timeout to more than 60 seconds |

After a 503, the SDK sends reads and heartbeats to another node. It does not retry writes such as publishing, because that could run them twice. Check whether the write took effect before you submit it again. You can ignore an occasional 503. If they continue, use the table above.

## Nodes

**The console shows old offline nodes.** They build up when the node name changes on every start. Set a fixed `Orbit__NodeId` and [retire](operations.en.md#retire-nodes-and-adjust-leases) the nodes you no longer use.

**A node keeps going offline and online.** Check the network between the node and the database, and whether the database responds too slowly. A node shows as offline after 10 seconds without a renewal.

**The service list is empty after a standalone restart.** This is expected. SQLite standalone mode clears ephemeral instances, and applications register again within seconds.

## Getting help

When you open an [issue](https://github.com/smallpeanutbaby/Orbit/issues), include the Orbit version, the kind of database, how it is deployed, the steps to reproduce the problem, and the server log from startup. Remove passwords, connection strings, and internal addresses from the log first.
