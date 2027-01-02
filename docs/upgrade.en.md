# Upgrade

[简体中文](upgrade.md) · **English**

Version 0.0.1 is the first public release. For a new deployment, follow the [quick start](quickstart.en.md) and skip this page. Use these steps when you upgrade to a later version. Requirements for specific versions will also appear here.

**Rehearse on a copy of the database first.** After the database is upgraded, you cannot roll back by restoring only the old program.

## Before you upgrade

1. Back up the database, and keep the current program, ticket key directory, and content key ring. With SQLite, stop all nodes first, then copy the entire data directory.
2. Record the number of services and persistent instances and the revisions of a few key configurations, so you can compare them after the upgrade.
3. Start the new version against the database copy. Confirm that the node is ready, configuration history is readable, instances can register, and configurations can be published.

## Upgrade

1. Stop all nodes in the cluster so that old and new versions do not write to the same database. If you use a [standby](recovery.en.md), upgrade it first.
2. Start one node with the new version, using the same cluster ID and settings. It upgrades the database before it accepts requests.
3. Check that `/health` reports ready and compare the data you recorded. Then start the remaining nodes and reload the console.
4. After all nodes are upgraded, update the client packages in your applications.

## Interruption and rollback

- **The database upgrade is interrupted.** Save the original database and the error, then restart the node. SQLite, PostgreSQL, and SQL Server roll back uncommitted steps. MySQL adds any missing tables on restart. If the upgrade still fails, investigate on a copy. Do not edit the step numbers in `orbit_schema`.
- **Your checks fail after the upgrade.** Stop all nodes running the new version. Restore the database backup, program, and keys from before the upgrade together. Writes made after the upgrade are not kept, so review them and enter them again.

## Version notes

### 0.0.7

**The database structure is unchanged. You can restart the nodes one at a time, and you can go back to the 0.0.6 program directly.** Old and new nodes can run together. Existing API behavior is unchanged, so clients keep working without an upgrade.

- **Publishing configurations is faster.** Releases and deletions that arrive together in one namespace are written together. Nothing needs to be set. Each release still affects only its own result.
- **Reading configurations and querying services is faster.** Requests that arrive together share one query. Nothing needs to be set.
- **Nodes can serve reads from memory.** After an application upgrades its [SDK](#sdks-for-007), configuration reads and service queries are served from [node memory](architecture.en.md#reads-from-node-memory), with content at most 1 second old. Older SDKs and programs that call the API directly still read the database every time. They never get old content, and they gain no speed from this. Set [`Orbit__ReadCacheMb`](settings.en.md#reads-from-node-memory) to 0 to turn it off.
- **Nodes far from the database are faster.** Each release, registration, and renewal needs fewer round trips to the database, with the largest reduction on PostgreSQL.
- **Reads through the Java SDK are faster.** This takes effect after you upgrade the SDK, without code changes. The request timeout now covers the whole reply. Waiting for the headers and receiving the body used to be timed separately.
- **Releases fail sooner when the database does not respond.** They wait up to 20 seconds, then return 503. The commit may still have taken effect, so read the current version before you retry.

For measurements, see [merged reads and releases](performance.en.md#merged-reads-and-releases), [reads served from node memory](performance.en.md#reads-served-from-node-memory), and [fewer write round trips](performance.en.md#fewer-write-round-trips) in the performance guide. For the rules, see the [architecture guide](architecture.en.md#rules-for-merged-requests).

#### SDKs for 0.0.7

Upgrade the SDKs in your applications after every server node has been upgraded. The new SDKs also work with server 0.0.6, but reads do not get faster.

| Language | How to upgrade |
| --- | --- |
| .NET | Upgrade the OrbitHub packages to 0.0.3 |
| Python | Upgrade `orbithub-client` to 0.0.2 |
| Java, Go, Node.js | Get the current code from the repository again, as described in the [installation steps](sdks.en.md#install) |

### 0.0.6

**The database structure is unchanged. You can restart the nodes one at a time, and you can go back to the 0.0.5 program directly.**

- **Registration and renewal are faster.** Heartbeats that arrive together are written together. Registrations, updates and removals that arrive together in one namespace are too. Nothing needs to be set. For measurements, see [performance](performance.en.md#merged-writes).
- **You can subscribe by pattern.** Use `order-*` to follow [many services or configurations](streams.en.md#subscribe-to-many-services-or-configurations-by-pattern), including ones added later. Use it after every node is upgraded, because older nodes return 400. .NET applications also need the OrbitHub packages at 0.0.2.
- **An unresponsive database fails sooner.** Registration, renewal and removal wait up to 20 seconds, then return 503.
- **Responses have new fields.** Service subscription events gain `service`, and the subscription directory gains `pattern`. If your own client rejects unknown fields, relax that check first.

While old and new nodes run together, the directory on old nodes shows pattern subscriptions with the kind `service-pattern` or `config-pattern`. This ends once every node is upgraded.

### 0.0.5

**This upgrade requires downtime, and you cannot go back by restoring only the 0.0.4 program.** The database gains tables for roles and configuration descriptions, and a column for canary priority, all added automatically at startup. Version 0.0.4 cannot start with the upgraded database, so follow the steps above: stop all nodes and back up first. Existing configuration, history, accounts, and canaries stay as they are. A canary in progress gets priority 50.

If you use an [off-site standby](recovery.en.md), upgrade it first. A 0.0.4 standby cannot receive backups from the new version.

The new features need no extra settings:

- **Configuration management.** In the console, you can [search by content, delete in bulk, and add descriptions](console.en.md#search-delete-in-bulk-and-describe).
- **Several canaries.** One configuration can [run several canaries at once](releases.en.md#run-several-canaries-at-once), matched by priority.
- **Roles.** Save a set of permissions as a [role](identity.en.md#reuse-permissions-with-roles) and assign it to several accounts.
- **Push monitoring.** There are new [metrics for pushes, failures, and latency](operations.en.md#push-monitoring), and two alert rules.
- **Offline snapshots.** The Java, Go, Python, and Node.js SDKs can [save the last content they read, encrypted](sdks.en.md#offline-snapshots), so an application can restart while Orbit is unavailable.

Behavior that changes after the upgrade:

- **Nodes start faster.** Startup no longer checks [all historical versions](performance.en.md#large-data-sets). It still does when you first enable encryption or change the key, which takes minutes with many versions.
- **Large services recover faster.** When a client accepts gzip, subscription content is [compressed](streams.en.md#compression-and-reconnecting). Do not let a reverse proxy compress or buffer these responses again.
- **Clients spread out their reconnects.** With the updated client packages and SDKs, the first reconnect waits a random 0.1 to 2 seconds instead of about 0.1 seconds. Older clients still work.
- **You can approve another canary while one is running.** Previously this always returned 409 with `config_canary_active`. Now it does so only if the new canary would leave another one without any clients, or if 10 canaries are already running.
- **Repeated fields are rejected.** A request whose JSON contains the same field twice returns 400. Previously the last value was used. Common JSON libraries do not produce such requests.
- **Responses have new fields.** Accounts have `roles`, release requests have `priority`, and configurations in lists and the overview have `description` and `match`. If you wrote a client that rejects unknown fields, relax that check first.

### 0.0.4

**Several people can approve configuration changes with their own accounts.** Previously only `admin` could approve. In the console, open **Accounts & access** and choose **Read and approve** for each approver, as described in [Set up approvers](identity.en.md#set-up-approvers). The database schema is unchanged, and existing accounts keep their access.

- **Remove approval rules before going back to 0.0.3.** The older version does not recognize them, so accounts that have one cannot sign in or call the API.
- **Administrators can submit requests in the console.** Administrators could only publish directly, and had no way to submit changes with mandatory approval on. They can now submit a request for another approver to approve.
- **One error code changed.** When an account without approval access calls an approval endpoint, the response is still 403, but the code is now `permission_denied` instead of `admin_required`.
- **There is a new role value.** For an account that can approve but not edit, the sign-in and overview endpoints return the `role` `approver`.

This version also fixes failed writes on PostgreSQL and SQL Server and several security issues. See the [engineering review](review.en.md#fixed-in-004). When you upgrade:

- **XML configuration can be nested up to 64 levels.** Very deep XML made every .NET application that read it exit, so anything deeper is rejected when you publish it.
- **Write requests must use UTF-8.** A request that declares another encoding gets 415. Requests that declare no encoding are not affected.
- **Check who can open the data directory.** With SQLite, the startup log warns you if other users on the machine can enter it. Orbit does not change the permissions of an existing directory, so run `chmod 700` as the message suggests.
- **You can monitor failed sign-ins.** There is a new metric, `orbit_login_failures_total`, and the log records the source address.

### 0.0.3

**Authentication is on by default from this version. Applications that send no username and password get 401.** Previously, without `Orbit__AdminToken`, the console and applications on the same machine did not need to sign in. The database schema has not changed, so you can go back to 0.0.2 directly.

If your deployment did not set `Orbit__AdminToken`, upgrade in this order:

1. Upgrade and restart the server. With SQLite, it generates the administrator password, shows it in the startup log, and saves it in the `admin-password` file in the data directory. With an external database, first set the same `Orbit__AdminToken` on all nodes. They do not start without it.
2. Sign in to the console as `admin`. Under **Accounts & access**, [create a service account](identity.en.md#supply-the-username-and-password-in-an-application) for each application.
3. Give each application its username and password, then restart it. Until then, it cannot renew its registration or receive configuration updates, so schedule this for a maintenance window.

For local tests without accounts, set `Orbit__AllowAnonymous=true` to restore the previous behavior. It cannot be combined with `Orbit__AllowRemote=true`.

Deployments that already set `Orbit__AdminToken` are not affected. Existing accounts and their passwords, previously called tokens, remain valid. When you upgrade the clients:

- **The parameters have new names.** The clients for all five languages take a username and a password in place of the token. Set both. For `OrbitHub.Extensions`, `OrbitClient__Token` is replaced by `OrbitClient__Username` and `OrbitClient__Password`.
- **Upgrade the server before the clients.** A 0.0.2 server does not accept a username and password.
- **Older clients still work.** The server continues to accept `Authorization: Bearer <password>`.

While the database is down and a node serves configuration from its copy in memory, `/health/read` still returns 200, but `status` is now `DEGRADED` instead of `UP`. Adjust monitoring scripts that check this field.

### 0.0.2

**This upgrade requires downtime, and you cannot go back by restoring only the 0.0.1 program.** The database gains a table for service settings and a column for canary targets, both added automatically at startup. Version 0.0.1 cannot start with the upgraded database, so follow the steps above: stop all nodes and back up first. The NuGet packages have their own version number and do not need to be updated at the same time.

Check before you upgrade:

- **Clients.** Service discovery responses and subscription events have a new `protected` field. If you wrote a client that rejects unknown fields, relax that check first.
- **SQL Server.** Have an administrator [turn on snapshot isolation](sqlserver.en.md#prepare-the-database) before you start the new version, so that reads and writes wait for each other less. Orbit also runs without it and says so in the startup log.

Behavior that changes after the upgrade:

- **Reading configuration during a database outage.** Nodes now [keep serving from a copy in memory](operations.en.md#keep-reading-configuration-during-a-database-outage) for up to 30 minutes by default. They used to return 503. Meanwhile the content can be out of date, and read access that was just revoked can keep working. Set `Orbit__OutageReadMinutes=0` if you cannot accept this. SQLite is not affected.
- **The database is unreachable at startup.** The server [retries for about a minute](settings.en.md#storage-and-operating-mode) before exiting. It used to exit at once. It does not listen on its port meanwhile, so give startup checks more time.
- **A node restarts after a crash.** It can use its own name again at once. The new process waits for the old record to expire and then takes over, within about 10 seconds by default. It used to exit with an error.
- **Kerberos encryption with PostgreSQL.** The server no longer tries it by default, which avoids slow connections when DNS is unavailable. Set `GSS Encryption Mode` in the connection string if you need it.
