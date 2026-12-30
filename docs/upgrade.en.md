# Upgrade from a development build to Orbit 0.0.1

[简体中文](upgrade.md) · **English**

**Rehearse the upgrade on a database copy first.** Older nodes cannot interpret approvals, accounts, and encrypted configuration content. Schedule a maintenance window to keep old and new nodes from writing to the same database at once. Replacing the executable alone cannot undo a data migration.

> Version numbers have been reset. Versions 0.1 through 0.5.1 were development builds and are older than 0.0.1. Version 0.0.1 includes everything in 0.5.1.

## Update from development build 0.5

At startup, this update adds the `orbit_services` table for service settings and a `targets` column to the release request table. Older nodes can no longer use the upgraded database, so stop all entry nodes in a cluster, update them, and start them again. Then update the clients and reestablish managed sessions. Before deploying, check that application metadata has not used the reserved key `orbit.registration`. Older servers may reuse an identifier on re-registration. During a mixed-version rollout, do not rely on renewal recovery after a weight change. With an older client, editing its managed instance can still interrupt renewals.

The server includes the console. After restarting, expand the desktop sidebar and check for `v0.0.1` and the **Quick jump** control. If using a reverse proxy, update static files as well and verify that `i18n.js`, `messages.en.js`, `errors.en.js`, `navigation.js`, `navigation.css`, and `theme.css` are reachable. Look for **English** on the sign-in page or toolbar. When deploying the bilingual console, update `messages.en.js`, `errors.en.js`, and `i18n.js` together and test language switching in the toolbar. The console can recalculate request sizes and split older configuration exports before importing them.

Backup snapshots now use [format 3](recovery.en.md#snapshot-format-and-consensus). If you run a remote standby, upgrade it before the primary.

With PostgreSQL, MySQL, or SQL Server, nodes now keep a copy of the configuration in memory and use it to [keep serving configuration reads](operations.en.md#keep-reading-configuration-during-a-database-outage) during a database outage. Previously, every request returned 503. If applications must not read older content, or revoked access must stop immediately, set `Orbit__OutageReadMinutes=0`. Each node uses up to about 64 MB of additional memory.

Time during a database outage no longer counts towards instance leases. After recovery, ephemeral instances that were healthy before the outage get a full new lease instead of expiring together.

With SQL Server, we recommend that you [turn on snapshot isolation](sqlserver.en.md#prepare-the-database) in the database before you start the new version. It greatly reduces deadlocks and delays during concurrent writes. Orbit also runs without it and says so in the startup log.

Discovery responses and subscription events now include a `protected` field. If a client rejects unknown JSON fields, relax that check first. Until you set a [protection threshold](api.en.md#protection-threshold), discovery behaves as before.

Deleting a namespace now permanently removes its configuration history, recycle bin, and finished release requests, and keeps only audit entries. Export or back up anything you need first. Namespaces deleted before this update may still have old history, which the update does not clean up. To clear it, recreate the namespace with the same ID, confirm that nothing in it needs to be kept, and delete it again.

In the new SDK, heartbeats, `StreamAsync`, and `SubscribeAsync` keep retrying after 408, 429, 499, and 5xx responses instead of throwing. If your alerts rely on that exception, check `IsStale` on service subscriptions and monitor server readiness instead. Applications that use offline snapshots should read configurations with `ReadAsync` instead of `GetAsync`, and read once before subscribing.

The new SDK [receives only the instances that changed](streams.en.md#receive-only-the-instances-that-changed) when it subscribes to a service. `StreamAsync` still delivers the complete list, so applications need no changes. Older servers ignore the request and keep sending complete lists, so you can upgrade the two in any order.

Error responses now include a [`code` field](errors.en.md). Existing fields and status codes stay the same. If a client rejects unknown JSON fields, relax that check before upgrading the server.

When you publish YAML, the server now rejects aliases to undefined anchors, including anchors defined later in the document. You can still read configurations that are already published, but correct them before you publish them again. The new `Orbit.Extensions` rejects this content too, so check YAML configurations that use aliases before you upgrade applications.

If the server cannot reach the database at startup, it now [retries for about one minute](settings.en.md#storage-and-operating-mode) before exiting. It previously exited after the first failure. If your deployment relies on that exit to detect failures, check `/health` or the startup logs instead.

Deployments where a reverse proxy provides HTTPS must also set `Orbit__TrustedProxies` after the upgrade before console sign-in works. Deployments without a proxy need no change. See the [operations guide](operations.en.md#access-through-an-https-reverse-proxy).

## Assess the scope of the upgrade

| Current development build | Changes to plan for |
| --- | --- |
| 0.4 | Stop the service for the upgrade. New tables store applications, quotas, connection leases, and consensus state. Quotas and etcd are off by default. Existing services receive no automatic application assignments. Backups use format 3 and restores still accept formats 1 and 2. Upgrade receivers first because older receivers cannot read the new format |
| 0.3 | Application endpoints still use Orbit’s `/api/v1`. The overview returns only configuration metadata. Use `GET /api/v1/configs` to read the content. Only administrators see nodes and audit events in the overview. Orbit validates configuration format on publication |
| 0.2 | Update clients, HTTP scripts, and the console together. Use Orbit’s JSON requests, `namespaceId`, `group`, `zone`, `key`, and revision-based watches. See the [HTTP guide](api.en.md) |
| 0.1 standalone SQLite | Import `instances` and `revisions` on a copy of the same file. Both legacy tables must exist. Verify the target cluster ID before first startup. The import marker applies to the entire SQLite file |

Orbit 0.0.1 strictly validates JSON request fields. Register instances with POST and modify them with PATCH. Edits, deregistration, and renewals accept `expectedState`. Use `expectedRevision: 0` to create a configuration and the revision you read for subsequent changes. Bulk import entries without a revision can only create new keys. Compare canary watch cursors for equality. Cursor values can decrease when the stable version becomes active again.

## Before shutdown

1. Record each cluster’s ID, node names, mode, timings, account tokens, ticket key directory, and database. Identify ephemeral registrations and verify that clients can register again after cutover.
2. With the existing version, record the service count and persistent addresses in each namespace, the current revisions and history of critical configurations, and one deleted key. Keep the old binaries, clients, native database backups, and matching keys. Try restoring to an isolated database.
3. For SQLite, stop all writers before making a backup. Retain the WAL because it may contain committed data. Alternatively, use SQLite’s online backup facility. For PostgreSQL, SQL Server, and MySQL, follow the backup procedure for the database platform.
4. Run the new release against the isolated database. Check readiness, read history, register an instance, write a new revision, verify that a watcher receives it, restart, and read it again. When changing engines, upgrade the original database before [migrating the cluster to another database](recovery.en.md).

## Perform the upgrade

Stop incoming writes and the existing processes. Verify that the backup is complete. Start one 0.0.1 node using the current cluster and lease settings. Orbit creates and migrates tables before listening for requests. Check readiness and identity, start the remaining nodes one at a time, then reload the console in your browser.

| Database step | Expected result |
| --- | --- |
| 1 · Legacy SQLite check | Imports old instances and history in batches. A final deletion row prevents older content from becoming active again. Original tables remain in place |
| 2 · Base schema | Creates tables for clusters, members, namespaces, lock rows, instances, configuration, and audit events |
| 3 · Release requests | Creates approval records. When a configuration keyring is set, rewrites history and request content by cluster while preserving original revisions |
| 4 · Accounts and runtime policy | Creates accounts, database roles, and cluster release policies. Checks required columns and types and rejects databases from later releases |
| 5 · Applications and governance | Creates application, quota, subscription directory, writer identity, and standby candidate records. Upgrade every component in the replication path before using the new snapshot format |
| 6 · Service settings and targeted canaries | Creates the service settings table and adds targeted IPs and labels to release requests |

Use these read-only queries to record the migration results. Each step ID identifies a completed capability. External databases skip SQLite-specific step 1.

```sql
SELECT step_id FROM orbit_schema ORDER BY step_id;
SELECT cluster_id, unhealthy_ms, expire_ms, standalone FROM orbit_clusters;
SELECT cluster_id, COUNT(*) FROM orbit_hosts WHERE ephemeral=0 GROUP BY cluster_id;
SELECT cluster_id, COUNT(*) FROM orbit_versions WHERE live=1 GROUP BY cluster_id;
SELECT role_name, source_id, snapshot_at FROM orbit_replica WHERE slot_id=1;
```

### Enable approvals and encryption

Create personal or service accounts first and verify their read/write scope and administrator review workflow. Stop all nodes in the target cluster. Set a consistent approval policy and keyring before restarting. Keep older keys temporarily during rotation. An entry node rejects protected writes if its release policy or active key differs from the target cluster’s. See [configuration releases and key rotation](releases.en.md).

Enabling encryption leaves historical plaintext in legacy SQLite source tables, previous backups, WAL files, exports, and logs. Compare the data and confirm the rollback plan before retiring old media according to your retention policy.

## Interrupted upgrades and rollback

- **Interrupted migration.** Preserve the original database and error details first. SQLite, SQL Server, and PostgreSQL roll back uncommitted migration work. MySQL commits table creation separately. Restarting can create missing tables. If types, existing indexes, or constraints are incompatible, have an administrator inspect a copy. Never bypass a step by editing its number directly.
- **Failed application checks.** Stop writes to the new version and save a copy of the failed environment. Restore the pre-upgrade database backup, application, clients, and keys together. Review any writes made during the maintenance window and reapply them individually if needed. Verify readiness and discovery before restoring traffic.
