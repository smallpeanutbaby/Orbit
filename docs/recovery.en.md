# Backups, cross-region replication, and failover

[简体中文](recovery.md) · **English**

This guide covers two tasks. During normal operation, copy a server cluster’s persistent data into a separate database. If the primary becomes unrecoverable, confirm that it is isolated, promote the standby, and verify client reads and writes.

**Use the timestamp of the last successfully applied snapshot to assess your recovery point.** Orbit transfers full snapshots asynchronously in one direction. File creation, cross-region transfer, and applying the snapshot all take time. The configured interval places no upper bound on data loss. If every commit must reach another region synchronously, configure synchronous replication in the database layer.

## Snapshot format and consensus

Only the same or a later version of Orbit can restore a snapshot, so upgrade the standby before the primary. After you enable consensus on the primary, do not restore a snapshot taken before that. Such snapshots have no record of the writer identity.

With [write consensus](consensus.en.md) enabled, the original etcd cluster must be online when the target runs `promote`. Supply the same connection settings. The standby requests a handoff using a candidate identity generated locally. Stop writes and isolate the old primary as described below. This prevents old entry nodes from serving stale reads or committing previously authorized transactions that are still in flight. If the local commit fails after the handoff, isolate both sides and retry promotion against the same standby directory or database.

## What a snapshot contains

| Restored from the snapshot | Recreate or supply separately |
| --- | --- |
| Applications and resource associations, configuration quotas and counters, service settings, write consensus binding | The SDK reestablishes subscriptions. The independent target generates its own candidate identity |
| Namespaces, persistent instances, stable configuration, retained history, and deletion markers for one `ClusterId` | Clients register ephemeral instances again. New processes rebuild node sessions, namespace locks, and expiration clocks |
| Approvals, canary state, dynamic account profiles, password digests, and retained audit records | Server settings, the administrator password, session ticket keys, configuration keyring, snapshot key, monitoring settings, and health probes |

Export clusters sharing a database separately. **Use a dedicated empty database for each receiving pipeline.** Until promotion, only the standby process may write to its target. Keep this database separate from test databases, other clusters, and application tables. Preserve the cluster ID on restore. The target may use a different database engine. To rename or merge clusters, use [configuration export and import](releases.en.md) and register services again.

## Run a local failover drill

Install the .NET 10 SDK, Bash, OpenSSL, and curl. Open a fresh terminal in the repository root without inheriting production settings. The drill stores its data in a newly created temporary directory and uses local ports 18871 and 18872.

```bash
set -euo pipefail
dotnet build src/Orbit -c Release
dll="$PWD/src/Orbit/bin/Release/net10.0/Orbit.dll"
lab=$(mktemp -d)
export Orbit__Provider=SQLite Orbit__Mode=Standalone Orbit__ClusterId=demo
export Orbit__ConfigKeys="$(openssl rand -base64 32)"
export Orbit__Recovery__Key="$(openssl rand -base64 32)"
export Orbit__Recovery__Path="$lab/shared/latest.orbit"
export Orbit__DataDirectory="$lab/primary"
export Orbit__AdminToken="$(openssl rand -hex 32)"
base=http://127.0.0.1:18871
dotnet "$dll" --contentRoot "$PWD/src/Orbit" --urls "$base" >"$lab/primary.log" 2>&1 &
pid=$!
trap 'if [ -n "${pid:-}" ]; then kill "$pid" 2>/dev/null || true; fi' EXIT
curl -fsS --retry 20 --retry-connrefused --retry-delay 1 "$base/health"
curl -fsS -u "admin:$Orbit__AdminToken" -X PUT "$base/api/v1/configs" -H 'Content-Type: application/json' \
  -d '{"key":"cutover","content":"before","expectedRevision":0}'
Orbit__Recovery__Action=backup dotnet "$dll"
```

Keep the terminal open. When you see `backup cluster=demo snapshot=…`, load the snapshot into the standby from the same terminal. The standby rejects normal server startup until promoted.

```bash
export Orbit__DataDirectory="$lab/standby"
Orbit__Recovery__Action=restore dotnet "$dll"
kill "$pid"
wait "$pid"
pid=
Orbit__Recovery__Action=promote dotnet "$dll"
base=http://127.0.0.1:18872
dotnet "$dll" --contentRoot "$PWD/src/Orbit" --urls "$base" >"$lab/new-primary.log" 2>&1 &
pid=$!
curl -fsS --retry 20 --retry-connrefused --retry-delay 1 "$base/health"
curl -fsS -u "admin:$Orbit__AdminToken" "$base/api/v1/configs?key=cutover"
curl -fsS -u "admin:$Orbit__AdminToken" -X PUT "$base/api/v1/configs" -H 'Content-Type: application/json' \
  -d '{"key":"cutover","content":"after"}'
curl -fsS -u "admin:$Orbit__AdminToken" "$base/api/v1/configs/history?key=cutover"
kill "$pid"
wait "$pid"
pid=
printf 'Drill data saved in %s\n' "$lab"
```

The first read should return `before`. The new write should have a higher revision, and history should list `after` followed by `before`. The drill leaves both temporary databases and the snapshot in place. Archive them if needed before closing the terminal. Promotion accepts snapshots up to 300 seconds old by default. If you pause for more than five minutes, restart the drill from the beginning.

## Set up cross-region file transfer

1. **Primary region.** Enable periodic backups on one node. Set `Orbit__Recovery__IntervalSeconds=60`, `Orbit__Recovery__Path=/mnt/ship/orders.orbit`, and a dedicated `Orbit__Recovery__Key`. Leave the interval at 0 on the other nodes. Each export writes a temporary file in the destination directory, flushes it to disk, and replaces the target.
2. **Transfer.** Use a cross-region volume supplied by the operations team, or copy the complete file to a temporary file in the destination directory and rename it atomically. Orbit produces and consumes files. The deployment team manages storage, bandwidth, path permissions, and archives. Retaining only the latest snapshot prevents recovery to an earlier point after an operator error.
3. **Standby region.** Configure a dedicated empty database, the same cluster ID, lease settings, keyring, and snapshot key, and a local receiving path. Verify with `restore` once, then run the following long-lived process. It opens no HTTP port.

```bash
Orbit__Recovery__Action=follow Orbit__Recovery__IntervalSeconds=10 dotnet Orbit.dll
```

4. **Monitoring.** Check `snapshot` and `ageMs` in the standby logs. The first is the source database’s Unix timestamp in milliseconds. The second depends on synchronized clocks across both regions. Monitor file timestamps, process exits, synchronization failures, sustained snapshot lag, and free disk space. Confirm that the standby applied the snapshot even if the primary reported a successful export.
5. **Recovery verification.** Run `restore` and an isolated promotion drill against another empty database. Check configuration containing Chinese characters and multiline values, deletions, history, approvals, and grants. Verify that revision and event numbers still increase.

Each snapshot comes from a consistent database read transaction. The receiver validates the file, frame order, source, mode, and leases, and checks configuration keys before and after applying the snapshot. Incomplete transfers and failed transactions leave the last successfully applied data intact. Duplicate timestamps are skipped and older ones rejected. For large snapshots, reserve enough space for the read snapshot, transaction logs, received file, and temporary files.

Every snapshot contains all data, and the standby replaces its copy as a whole. With a lot of data, exporting and importing each take [tens of seconds to several minutes](performance.en.md#large-data-sets). Set the backup interval longer than both together, and set `MaxAgeSeconds` longer than the backup interval, transfer, and import combined. Otherwise the snapshot is already too old to promote when the standby finishes importing it.

## Respond to a primary database outage

1. Stop new writes. Isolate the old primary and its nodes using database permissions, network controls, or shutdown. Verify that they can no longer accept writes. **Do not promote if you cannot confirm isolation.** Orbit has no cross-database arbitration.
2. In the standby region, check when the last snapshot was successfully applied and assess whether losing subsequent writes is acceptable. Review account revocations, disabled accounts, key rotations, and emergency configuration rollbacks since that snapshot. If necessary, obtain a final snapshot from the old primary. Stop `follow`.
3. Run `Orbit__Recovery__Action=promote dotnet Orbit.dll` in the standby region. Investigate snapshots older than `MaxAgeSeconds`, clocks moving backward, or key or policy mismatches before proceeding. After promotion, the standby becomes the primary and the old receiver cannot overwrite it.
4. Start one node with the original approval and authentication policies. Verify that `/health` succeeds and `/api/v1/identity` returns the correct cluster. Review the audit log and reapply any missing access revocations before admitting client traffic. Check persistent instance probes, reads and writes of new configuration, and ephemeral instance registration.
5. Join the remaining nodes one at a time. Once the new primary has accepted writes, avoid switching directly back to the old database. Archive the old environment, initialize a fresh standby using a snapshot from the new primary, and reestablish replication.

[Settings](settings.en.md) · [Incidents and alerts](operations.en.md) · [Recovery regression tests](../tests/recovery.py) · [Cross-database tests](../tests/portable.py)

## Interpret local drill results

Two runs of the same SQLite failure scenario took **2.95 seconds** and **16.36 seconds**. Timing began after the old primary process had stopped and included promotion, startup of the new process, a verification read, and a new write. Other builds and database tests ran concurrently with the second drill. Both runs had already applied the latest snapshot. The measurements exclude failure detection, isolation checks, operator decisions, cross-region transfer, and traffic switching. They cannot establish a production recovery time objective.

[replication.py](../tests/replication.py) separately verifies continuous replication. It starts the receiver, publishes two successive versions at the source, and verifies that the standby applies both. It then stops the old primary, promotes the standby, and writes a third version. Restarting the old receiver must fail, and the third version must remain readable.
