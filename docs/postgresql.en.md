# Run Orbit with PostgreSQL

[简体中文](postgresql.md) · **English**

[Choose a database](databases.en.md) · [Deployment](deployment.en.md) · [Server settings](settings.en.md) · [Backup and recovery](recovery.en.md)

Several Orbit nodes can share one PostgreSQL database. Orbit is tested with PostgreSQL 16 and 17 and connects through Npgsql. No extensions are needed.

## Prepare the database

Connect with `psql` as an administrator and create a dedicated account and database. Replace the password with a random value, for example from `openssl rand -hex 32`.

```sql
CREATE ROLE orbit LOGIN PASSWORD 'change-me';
CREATE DATABASE orbit;
REVOKE CONNECT ON DATABASE orbit FROM PUBLIC;
GRANT CONNECT ON DATABASE orbit TO orbit;
\connect orbit
GRANT USAGE, CREATE ON SCHEMA public TO orbit;
```

Orbit creates its tables at startup, so the account must be able to create objects in `public`. It does not need to be a superuser or to create databases. Use the same account on all nodes so that all tables have the same owner.

## Connection string

```text
Host=db.example.internal;Port=5432;Database=orbit;Username=orbit;Password=...;SSL Mode=VerifyFull;Root Certificate=/etc/orbit/ca.crt;Maximum Pool Size=30
```

| Field | Notes |
| --- | --- |
| `SSL Mode` | Use `VerifyFull` for remote connections. It verifies the certificate and the host name. `Require` encrypts the connection but does not verify the server |
| `Root Certificate` | The CA that issued the database certificate. Omit it for a public CA |
| `Maximum Pool Size` | The most connections one node opens, 100 by default. PostgreSQL accepts 100 in total by default, so lower this value when you run several nodes |
| `Timeout` | How long to wait for a connection, 15 seconds by default. With automatic failover, set it to 3 seconds to give up quickly on a server that does not respond |

## Start and verify

For containers, follow [Docker with an external database](deployment.en.md#docker-with-an-external-database). The commands below start Orbit from source. Pass the connection string and administrator password through environment variables. Keep them out of command lines and source control.

```bash
export Orbit__Provider=PostgreSQL
export Orbit__ConnectionString="${ORBIT_DATABASE:?Set the database connection string}"
export Orbit__AdminToken="${ORBIT_ADMIN_TOKEN:?Set the administrator password}"
export Orbit__ClusterId=shop Orbit__NodeId=shop-1
export ASPNETCORE_URLS=http://127.0.0.1:8848
dotnet run --project src/Orbit -c Release
```

In another terminal, check the database and the node:

```bash
base=http://127.0.0.1:8848
curl -fsS "$base/health"
curl -fsS -H "Authorization: Bearer $ORBIT_ADMIN_TOKEN" "$base/api/v1/overview?compact=true" |
  python3 -c 'import json,sys; o=json.load(sys.stdin); print(o["provider"], o["clusterId"], [n["nodeId"] for n in o["nodes"]])'
```

The second command should print `PostgreSQL shop ['shop-1']`. To start another node, keep the database, cluster ID, and administrator password, and change the node name to `shop-2` and the port to `8849`. For production installation, see [Deployment](deployment.en.md).

## Storage behavior

| Topic | Notes |
| --- | --- |
| Table creation and upgrades | When several nodes start together, a transaction-level advisory lock lets only one of them create tables. A failure rolls everything back |
| Concurrent writes | Uses read committed isolation and row locks. Configuration writes in one namespace run one after another, and writes that arrive together [share one transaction](architecture.en.md#rules-for-merged-requests). Different namespaces do not affect each other |
| Reads | Uses repeatable read, so all queries in one request see the same data |
| Kerberos encryption | Off by default, because it delays every new connection by more than ten seconds when DNS is unavailable. Set `GSS Encryption Mode` in the connection string if you need it |
| Case | Service names and configuration keys are case-sensitive |
| Deadlocks | Reads are retried automatically. Writes are rolled back and return 503. The SDK retries heartbeats. Submit other operations, such as publishing, again |
| Database restarts and failovers | Nodes reconnect within seconds. During the outage, they [read configuration from memory](operations.en.md#keep-reading-configuration-during-a-database-outage) |

## High availability

Orbit must connect to the writable primary. It does not use read replicas. We recommend Patroni for the primary and standby, with HAProxy next to each Orbit node. For the settings, see [Fail over the database automatically](operations.en.md#fail-over-the-database-automatically). This setup was [tested](performance.en.md#power-loss-and-network-partitions) on PostgreSQL 16. After the primary lost power, writes resumed in about 23 seconds, and no confirmed publication was lost.

- **Use synchronous replication.** With asynchronous replication, a failover can lose the last few writes, including configuration that was just published.
- **Do not rely on several hosts in the connection string.** When the old primary does not respond, the driver keeps trying to reach it and causes pauses.
- **Keep nodes in the same region as the primary.** One heartbeat takes 2 round trips to the database, so [distance slows nodes down](operations.en.md#distance-between-orbit-nodes-and-the-database).

If you use the failover of a managed cloud database, practice it before you go live, and check that nodes become ready and can read and write. Transaction pooling in PgBouncer has not been tested. Each node has its own pool, so you usually do not need another layer.

## Routine maintenance

- **Backups.** Use `pg_dump` or the point-in-time recovery of your platform. Also export [Orbit snapshots](recovery.en.md), which you can restore to a different kind of database.
- **Cleanup.** Renewals of instances and nodes update a small number of rows very often. Keep `autovacuum` on.
- **Monitoring.** Watch connections, lock waits, and the Orbit metrics `orbit_connection_seconds` and `orbit_database_seconds`.

## Common problems

| Symptom | What to do |
| --- | --- |
| `28P01: password authentication failed` | The username or password is wrong. Orbit exits at once. Correct it and start again |
| `3D000: database "orbit" does not exist` | Create the database first. Orbit does not create it |
| `42501: permission denied for schema public` | The `GRANT ... ON SCHEMA public` statement above was not run, or was run in a different database |
| `Exception while performing SSL handshake` | Check the certificate that `Root Certificate` points to, and that `Host` matches the host name in the server certificate |
| `53300: sorry, too many clients already` | Too many connections. [Lower the pool size of each node](operations.en.md#set-the-database-connection-pool) |
| Repeated messages that the database cannot be reached | Check the address, port, firewall, and `pg_hba.conf`. Orbit exits after about a minute without a connection |

## Acceptance tests

Before you use another version or a managed service, run the multi-node tests in this repository against a **dedicated, empty database**. They leave data behind, so never point them at a database in use.

```bash
dotnet build src/Orbit -c Release
(
  set -e
  export ORBIT_TEST_PROVIDER=PostgreSQL
  export ORBIT_TEST_CONNECTION_STRING="${ORBIT_TEST_DATABASE:?Set the connection string of the test database}"
  for suite in cluster releases services outage
  do
    python3 -B "tests/$suite.py"
  done
)
```

For all tests, see [Testing](testing.en.md#postgresql-and-mysql).
