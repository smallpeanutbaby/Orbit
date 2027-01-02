# Run Orbit with MySQL

[简体中文](mysql.md) · **English**

[Choose a database](databases.en.md) · [Deployment](deployment.en.md) · [Server settings](settings.en.md) · [Backup and recovery](recovery.en.md)

Several Orbit nodes can share one MySQL database. Orbit is tested with MySQL 8.0 and 8.4 and connects through MySqlConnector. MariaDB and MySQL 5.7 have not been tested.

## Prepare the database

Connect as an administrator and create a dedicated database and account. Replace the password with a random value, for example from `openssl rand -hex 32`.

```sql
CREATE DATABASE orbit CHARACTER SET utf8mb4 COLLATE utf8mb4_bin;
CREATE USER 'orbit'@'%' IDENTIFIED BY 'change-me' REQUIRE SSL;
GRANT SELECT, INSERT, UPDATE, DELETE, CREATE, ALTER, INDEX ON orbit.* TO 'orbit'@'%';
```

Orbit creates its tables at startup. These permissions are enough, and it needs no access to other databases. Replace `%` with the network of your Orbit nodes to restrict where connections can come from.

## Connection string

```text
Server=db.example.internal;Port=3306;Database=orbit;User ID=orbit;Password=...;SSL Mode=VerifyFull;SSL CA=/etc/orbit/ca.pem;Maximum Pool Size=30
```

| Field | Notes |
| --- | --- |
| `SSL Mode` | Use `VerifyFull` for remote connections. It verifies the certificate and the host name. `Required` encrypts the connection but does not verify the server |
| `SSL CA` | The CA that issued the database certificate. Omit it for a public CA |
| `Maximum Pool Size` | The most connections one node opens, 100 by default. MySQL accepts 151 in total by default, so lower this value when you run several nodes |

Certificates that MySQL generates by itself do not contain a host name and only work with `VerifyCA`. For production, install a certificate that matches the host name.

## Start and verify

For containers, follow [Docker with an external database](deployment.en.md#docker-with-an-external-database). The commands below start Orbit from source. Pass the connection string and administrator password through environment variables. Keep them out of command lines and source control.

```bash
export Orbit__Provider=MySQL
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

The second command should print `MySQL shop ['shop-1']`. To start another node, keep the database, cluster ID, and administrator password, and change the node name to `shop-2` and the port to `8849`. For production installation, see [Deployment](deployment.en.md).

## Storage behavior

| Topic | Notes |
| --- | --- |
| Table creation and upgrades | When several nodes start together, a named lock lets only one of them create tables. MySQL commits each table immediately. After a failure, start again and Orbit creates the missing ones |
| Table format | Uses InnoDB and `utf8mb4_bin` regardless of the database defaults. Service names and configuration keys are case-sensitive |
| Concurrent writes | Uses read committed isolation and row locks. Configuration writes in one namespace run one after another, and writes that arrive together [share one transaction](architecture.en.md#rules-for-merged-requests). Different namespaces do not affect each other |
| Reads | Uses repeatable read, so all queries in one request see the same data |
| Deadlocks | Reads are retried automatically. Writes are rolled back and return 503. The SDK retries heartbeats. Submit other operations, such as publishing, again |
| Database restarts and failovers | Nodes reconnect within seconds. During the outage, they [read configuration from memory](operations.en.md#keep-reading-configuration-during-a-database-outage) |

## High availability

Orbit must connect to the writable primary. It does not use read replicas. Let InnoDB Cluster, a managed cloud database, or a similar solution handle failover. Orbit waits during a failover and reconnects by itself.

With asynchronous replication, a failover can lose the last few writes, including configuration that was just published. If that is not acceptable, use semisynchronous replication or Group Replication.

We recommend three MySQL servers in an InnoDB Cluster, with MySQL Router next to each Orbit node. See [Fail over MySQL](operations.en.md#fail-over-mysql). If you use the failover built into a cloud database, practice it before you go live, and check that nodes become ready and can read and write. Keep nodes in the same region as the primary, because [distance slows them down](operations.en.md#distance-between-orbit-nodes-and-the-database).

Writing to several primaries at once is not supported. With Group Replication, use single-primary mode.

## Routine maintenance

- **Backups.** Use `mysqldump --single-transaction` or the point-in-time recovery of your platform. Also export [Orbit snapshots](recovery.en.md), which you can restore to a different kind of database.
- **Monitoring.** Watch connections, lock waits, and the Orbit metrics `orbit_connection_seconds` and `orbit_database_seconds`.
- **Time.** Leases use the clock of the database server. A large jump makes instances expire too early or too late, so keep the clock synchronized.

## Common problems

| Symptom | What to do |
| --- | --- |
| `Access denied for user` | The username, password, or source address does not match, or the account requires TLS and the connection is not encrypted. Orbit exits at once. Correct it and start again |
| `Access denied ... to database` | The database does not exist, or the `GRANT` statement above was not run. Orbit does not create the database |
| `Too many connections` | [Lower the pool size of each node](operations.en.md#set-the-database-connection-pool) |
| `SSL Authentication Error` or a certificate error | Check the certificate that `SSL CA` points to, and that `Server` matches the host name in the server certificate |
| Repeated messages that the database cannot be reached | Check the address, port, and firewall. Orbit exits after about a minute without a connection |

## Acceptance tests

Before you use another version or a managed service, run the multi-node tests in this repository against a **dedicated, empty database**. They leave data behind, so never point them at a database in use.

```bash
dotnet build src/Orbit -c Release
(
  set -e
  export ORBIT_TEST_PROVIDER=MySQL
  export ORBIT_TEST_CONNECTION_STRING="${ORBIT_TEST_DATABASE:?Set the connection string of the test database}"
  for suite in cluster releases services outage
  do
    python3 -B "tests/$suite.py"
  done
)
```

For all tests, see [Testing](testing.en.md#postgresql-and-mysql).
