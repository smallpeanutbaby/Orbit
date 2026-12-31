# Run Orbit with SQLite

[简体中文](sqlite.md) · **English**

[Choose a database](databases.en.md) · [Deployment](deployment.en.md) · [Server settings](settings.en.md) · [Backup and recovery](recovery.en.md)

SQLite is the default database and needs no installation or setup. It suits a single server. In benchmarks, one node handled 5,000 instances. If the service must continue when a node stops, use [PostgreSQL](postgresql.en.md), [MySQL](mysql.en.md), or [SQL Server](sqlserver.en.md).

## Choose the data directory

By default, data is stored in `data/orbit.db` under the startup directory. For regular use, set a fixed directory so that replacing the program files does not lose it:

```bash
Orbit__DataDirectory=/var/lib/orbit/data dotnet Orbit.dll
```

- The account that runs Orbit needs read and write access to the directory. It cannot be inside `wwwroot`.
- Any local user who can open `orbit.db` can read all data without a token. Orbit creates the directory for its own account only. If you create it yourself, run `chmod 700`. With authentication enabled, the startup log warns you when other users can enter the directory.
- Keep it on a local disk. File locks on network file systems such as NFS and SMB are unreliable and can corrupt the database.
- `Orbit__ConnectionString` is not allowed. The data directory alone decides the location.

Files in the directory:

| File | Purpose |
| --- | --- |
| `orbit.db` | All data |
| `orbit.db-wal`, `orbit.db-shm` | Writes that have not been merged yet, and their index. They exist while Orbit runs and must not be left out of a copy |
| `server.lock` | Stops two processes from using one directory in standalone mode |

## Operating modes

| Mode | Behavior |
| --- | --- |
| `Standalone`, the default | Allows one process. A restart clears ephemeral instances, and applications register again. Persistent instances, configuration, and accounts are kept |
| `Cluster` | Several processes on one machine can share a database file to test multiple nodes. It does not work across machines |

## Storage behavior

- **Writes are queued.** SQLite allows one writer at a time, so registrations, renewals, and publications run one after another. Reads are not affected.
- **Crash recovery.** SQLite uses a write-ahead log. After a process crash, restart Orbit to continue. Writes that were already confirmed are not lost.
- **No copy in memory.** The database is local, so [configuration reads during a database outage](operations.en.md#keep-reading-configuration-during-a-database-outage) do not apply. While Orbit is stopped, applications keep the configuration and instance lists they already have.

## Back up

Do not copy `orbit.db` directly while Orbit is running, because the copy can be incomplete. There are two reliable methods.

**The online backup built into SQLite.** Orbit keeps running, and the result is a database file you can use as is.

```bash
sqlite3 /var/lib/orbit/data/orbit.db ".backup '/var/backups/orbit.db'"
```

To restore, stop Orbit and move the three existing database files away. Put the backup in their place as `orbit.db`, check that the account can read and write it, and start Orbit.

**Encrypted Orbit snapshots.** You can create them on a schedule and import them into another database. See [Backups and failover](recovery.en.md). Snapshots do not include ephemeral instances.

## Move to another database

Move to an external database when you approach several thousand instances, need more than one node, or see writes waiting noticeably longer. See [Move to another database](databases.en.md#move-to-another-database).

## Common problems

| Symptom | What to do |
| --- | --- |
| Startup reports that `server.lock` is used by another process | Another Orbit process uses the same directory. Stop it, or give the new process a different directory |
| No write permission | Check the owner of the directory. In the container, the user ID is 1654. Grant it access when you mount a host directory |
| The service list is empty after a restart | Standalone mode clears ephemeral instances. Applications register again within seconds |
| The database file keeps growing | Most of it is configuration history. Only 30 changes are kept per key. Freed space is reused for new data, but the file does not shrink by itself |
