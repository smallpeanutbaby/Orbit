# Choose a database

[简体中文](databases.md) · **English**

[SQLite](sqlite.en.md) · [PostgreSQL](postgresql.en.md) · [MySQL](mysql.en.md) · [SQL Server](sqlserver.en.md) · [Server settings](settings.en.md#storage-and-operating-mode)

Orbit supports four databases with the same features. Choose one with `Orbit__Provider`. For a single server, use the default SQLite. For several nodes, use the database your team already operates.

| | SQLite | PostgreSQL | MySQL | SQL Server |
| --- | --- | --- | --- | --- |
| Separate installation | Not needed | Needed | Needed | Needed |
| Nodes on several machines | Not supported | Supported | Supported | Supported |
| Configuration reads, registration, and discovery during an outage | Not applicable. The database is local | [Supported](operations.en.md#keep-working-during-a-database-outage) | Supported | Supported |
| Tested versions | Included with Orbit | 16 and 17 | 8.0 and 8.4 | 2022 |
| Ran well in benchmarks | 10,000 instances | 10,000 instances | 10,000 instances | 10,000 instances |
| Update notification p95 at that size | 0.3 seconds | 0.3 seconds | 0.8 seconds | 0.8 seconds |
| Automatic failover | Not applicable | [Verified with Patroni](operations.en.md#fail-over-the-database-automatically) | [Verified with InnoDB Cluster](operations.en.md#fail-over-mysql) | [Verified with Pacemaker](operations.en.md#fail-over-sql-server), Windows Server Failover Clustering not verified |
| Preparation | Choose a data directory | [Create a database and account](postgresql.en.md#prepare-the-database) | [Create a database and account](mysql.en.md#prepare-the-database) | [Create a database and turn on snapshot isolation](sqlserver.en.md#prepare-the-database) |

The benchmarks ran the load generator, Orbit, and the database on one 4-core machine, so separate machines should do better. See [Performance](performance.en.md#benchmark-with-thousands-of-instances). Other versions have not been tested. Run the acceptance tests at the end of each database page before you use one.

If you have no preference, choose PostgreSQL. Of the three external databases, it delivered updates fastest with 10,000 instances, and its automatic failover needs only two database servers.

## Requirements for every database

- **Use a separate database.** Keep it apart from business tables to avoid mistakes and competition for resources.
- **Create the database and account first.** Orbit creates and upgrades its tables but does not create the database itself. The account needs to create tables and indexes and to read and write data.
- **Limit connections.** The pools of all nodes together must stay below the database limit. See [Set the database connection pool](operations.en.md#set-the-database-connection-pool).
- **Encrypt the connection.** If the database is on another machine, turn on TLS in the connection string and verify the certificate.
- **Plan for high availability.** Nodes coordinate through the database. When it stops, nodes keep configuration reads, registration, and discovery working from memory for up to 30 minutes by default. Nothing else works. Adding Orbit nodes does not prevent this.
- **Keep nodes close to the database.** Nodes and the primary belong in the same region, because [distance slows them down](operations.en.md#distance-between-orbit-nodes-and-the-database).
- **Do not edit tables by hand.** Use the console or the API, which also write the audit log and history.

## Data volume

Orbit cleans up its own data, so there is no routine maintenance.

| Data | Kept for |
| --- | --- |
| Ephemeral instances, nodes, and subscriptions | Removed automatically after renewal stops. Records of offline nodes stay until you [retire them](operations.en.md#retire-nodes-and-adjust-leases) |
| Configuration history | The latest 30 changes for each key |
| Audit log | 30 days |
| Release requests | Kept forever. Check the size of this table from time to time |

Instances, nodes, and subscriptions change often but have few rows. Disk usage depends mostly on the size of your configuration and its history.

## Several clusters in one database

Clusters with different `Orbit__ClusterId` values keep separate data and can share one database. They also share its failures and its performance, so give production its own database.

## Move to another database

Changing `Orbit__Provider` or the connection string only changes the target. It does not bring your data along. To move data, export a [snapshot](recovery.en.md) and import it. This works between any of the four databases. The following example moves from SQLite to PostgreSQL.

1. Prepare a new, empty database. Do not start Orbit on it yet.
2. Export the existing data. The node can keep running, but later changes are not in the snapshot, so stop publishing before the final move.

   ```bash
   export Orbit__Recovery__Key="$(openssl rand -base64 32)"
   export Orbit__Recovery__Path="$PWD/move/latest.orbit"
   export Orbit__ClusterId=default
   Orbit__Recovery__Action=backup Orbit__DataDirectory="$PWD/src/Orbit/data" \
     dotnet src/Orbit/bin/Release/net10.0/Orbit.dll
   ```

3. Stop the old node, import the snapshot into the new database, and promote it.

   ```bash
   export Orbit__Provider=PostgreSQL Orbit__Mode=Cluster
   export Orbit__ConnectionString="${ORBIT_DATABASE:?Set the connection string of the new database}"
   Orbit__Recovery__Action=restore dotnet src/Orbit/bin/Release/net10.0/Orbit.dll
   Orbit__Recovery__Action=promote dotnet src/Orbit/bin/Release/net10.0/Orbit.dll
   ```

4. Start a node on the new database. Check the configuration, history, and persistent instances, then point your applications at it.

A snapshot does not include ephemeral instances. Applications register again when they connect to the new node. If configuration encryption was on, the new node needs the same `Orbit__ConfigKeys`. By default, `promote` requires a snapshot that is less than 5 minutes old. If it is older, export it again. With a lot of data, the import itself takes minutes, so raise `Orbit__Recovery__MaxAgeSeconds` according to the [measured times](performance.en.md#large-data-sets).
