# Run Orbit with SQL Server

[简体中文](sqlserver.md) · **English**

[Choose a database](databases.en.md) · [Deployment](deployment.en.md) · [Server settings](settings.en.md) · [Backup and recovery](recovery.en.md) · [Testing](testing.en.md)

Orbit connects to SQL Server through Dapper and `Microsoft.Data.SqlClient`. Set `Orbit__Provider=SqlServer` or use the alias `mssql`. Each Orbit process connects to one database. Multiple nodes can share the same writable database.

## Prepare the database

1. Create a dedicated database such as `orbit` in advance. At startup, the node creates application tables and indexes and records the schema version. Grant the connection account the necessary permissions for these operations and for reading and writing the tables. Use the same default schema on all nodes, usually `dbo`.
2. Use SQL Server 2016 or later with [DATEDIFF_BIG](https://learn.microsoft.com/sql/t-sql/functions/datediff-big-transact-sql) support. Before deployment, run the checks below with the engine version, compatibility level, identity, and network you intend to use.
3. Turn on snapshot isolation in the target database. Orbit uses it for reads, so reads and writes do not wait for each other. Orbit also runs without it, but frequent concurrent writes then cause deadlocks and noticeable delays, and the startup log says so. Restart nodes that are already running. Azure SQL has it on by default.

   ```sql
   ALTER DATABASE CURRENT SET ALLOW_SNAPSHOT_ISOLATION ON;
   ```

4. Verify that nodes can reach the database and validate its certificate. For Windows integrated authentication, replace the hostname, port, and database name in this example. For SQL logins, have your deployment platform inject the full connection string with credentials. Keep it out of source control.

```text
Server=tcp:db.example.internal,1433;Database=orbit;Integrated Security=true;Encrypt=true;TrustServerCertificate=false
```

For remote connections, the server certificate must match the connection address, and the node must trust the issuing chain. See [certificate validation in SqlClient](https://learn.microsoft.com/sql/connect/ado-net/encryption-and-certificate-validation). The certificate settings in the LocalDB test script apply only to the temporary instance it creates.

## Start and verify

For containers, follow [Docker with an external database](deployment.en.md#docker-with-an-external-database). Run this PowerShell example from the repository root. Have the deployment platform set `ORBIT_SQLSERVER_DSN` and `ORBIT_ADMIN_TOKEN` first. The command binds only to the loopback address.

```powershell
if (-not $env:ORBIT_SQLSERVER_DSN -or -not $env:ORBIT_ADMIN_TOKEN) {
    throw 'Set the dedicated database connection string and administrator password first'
}
$env:Orbit__Provider = 'SqlServer'
$env:Orbit__ConnectionString = $env:ORBIT_SQLSERVER_DSN
$env:Orbit__Mode = 'Cluster'
$env:Orbit__ClusterId = 'shop'
$env:Orbit__NodeId = 'shop-1'
$env:Orbit__AdminToken = $env:ORBIT_ADMIN_TOKEN
$env:ASPNETCORE_URLS = 'http://127.0.0.1:8848'
dotnet restore Orbit.slnx --locked-mode
if ($LASTEXITCODE -ne 0) { throw 'Dependency restore failed' }
dotnet run --project src/Orbit --no-restore -c Release
```

Open a second terminal with the same administrator password and verify the active provider and target cluster. The health check should report `UP` and the overview should show `SqlServer`, `shop`, and `shop-1`.

```powershell
$base = 'http://127.0.0.1:8848'
Invoke-RestMethod "$base/health"
$headers = @{ Authorization = "Bearer $env:ORBIT_ADMIN_TOKEN" }
Invoke-RestMethod "$base/api/v1/overview?compact=true" -Headers $headers |
    Select-Object provider, clusterId, nodeId, version
```

For a second node on the same host, reuse the connection string and cluster ID. Set the node name to `shop-2` and the port to `8849`. Publish a test configuration on the first node, then read it from the second and check the revision. When using console sign-in, approvals, content encryption, or consensus, align node policies and keys as described in [deployment settings](settings.en.md).

## Storage behavior

| Area | Implementation and checks |
| --- | --- |
| Concurrent startup | The [migrator](../src/Orbit.Infrastructure/Schema/Migrator.cs) uses `sp_getapplock` inside a transaction to serialize table and index creation. If the migration lock times out, check for other processes starting up and for lock waits in the database |
| Identifiers and encoding | The [SQL dialect](../src/Orbit.Infrastructure/Database/SqlDialect.cs) uses Unicode text columns with the `Latin1_General_100_BIN2` collation. Group names, service names, and configuration keys are case-sensitive |
| Cross-node writes | `UPDLOCK` protects critical rows. Business changes and audit records share a transaction. Writes run one at a time within a namespace, and [different namespaces do not wait for each other](performance.en.md#concurrent-writes-in-several-namespaces-on-sql-server). Monitor wait times for busy namespaces under load |
| Reads | Use [snapshot isolation](https://learn.microsoft.com/sql/connect/ado-net/sql/snapshot-isolation-sql-server), which needs some tempdb space. Without it, Orbit uses serializable transactions and retries after a deadlock |
| Database restarts and outages | By default, Orbit turns off the wait that the connection pool applies after a failure, so nodes reconnect as soon as the database is back. To keep the driver default, add `Pool Blocking Period=AlwaysBlock` to the connection string |
| Capacity | On one 4-core machine, up to 3000 instances ran well, and heartbeats and notifications slowed down clearly at 5000. See the [benchmark](performance.en.md#benchmark-with-thousands-of-instances) |
| Standby restore | The [standby importer](../src/Orbit.Infrastructure/Recovery/StandbyDatabase.cs) uses `IDENTITY_INSERT` to preserve revision, approval, and audit IDs. The restore identity must own the tables or hold [ALTER permission](https://learn.microsoft.com/sql/t-sql/statements/set-identity-insert-transact-sql) |
| Migrating existing data | Changing the connection string only redirects connections. Follow the [recovery guide](recovery.en.md) to import an encrypted snapshot into a new, dedicated target database. Verify its state and isolate the old primary before promotion |

Orbit’s node redundancy depends on the availability of the shared database. Automatic failover was tested with Pacemaker and synchronous-commit Always On replicas. See [Fail over SQL Server](operations.en.md#fail-over-sql-server) for the requirements. Windows Server Failover Clustering was not tested, so rehearse backup, failover, and recovery before going live.

## Reproduce CI on Windows

Install PowerShell 7, the .NET 10 SDK, Python 3.10+, [SQL Server Express LocalDB](https://learn.microsoft.com/sql/connect/ado-net/sql/sqlclient-support-localdb), and the ODBC version of `sqlcmd`. Run these commands from the repository root.

```powershell
dotnet restore src/Orbit/Orbit.csproj --locked-mode
if ($LASTEXITCODE -ne 0) { throw 'Dependency restore failed' }
dotnet build src/Orbit/Orbit.csproj -c Release --no-restore
if ($LASTEXITCODE -ne 0) { throw 'Build failed' }
./tests/sqlserver.ps1
```

The [verification script](../tests/sqlserver.ps1) creates a randomly named local instance and an empty database. It imports data from a temporary SQLite database, restores the same snapshot again, and promotes the target. It checks configuration containing Chinese characters, history, deletion markers, approvals, persistent instances, application relationships, configuration quotas, and IDs for new records. It then runs the cluster, identity, release, operations, quota, application, and subscription suites in sequence. A failure in any suite stops the job. The script removes the database and instance it created on exit.

## Verify against a dedicated test server

Regular multi-node tests leave data behind. Only use the following Bash example with a database dedicated to this test run. Build the server in Release mode first and supply the test database connection string.

```bash
(
  set -e
  export ORBIT_TEST_PROVIDER=SqlServer
  export ORBIT_TEST_CONNECTION_STRING="${ORBIT_SQLSERVER_TEST_DSN:?Set a dedicated test database connection string}"
  for suite in cluster identity releases operations quota applications streams
  do
    python3 -B "tests/$suite.py"
  done
)
```

The standalone [migration test](../tests/portable.py) requires another **new, empty database reserved exclusively for this test**. It registers the target as a standby and promotes it. Never point it at the regular test database, a shared development database, or production. The migration test skips this target by default if the dedicated empty database variable is missing.

```bash
(
  unset ORBIT_TEST_PROVIDER ORBIT_TEST_CONNECTION_STRING ORBIT_TEST_FRESH_POSTGRES ORBIT_TEST_FRESH_MYSQL
  ORBIT_TEST_FRESH_SQLSERVER="${ORBIT_EMPTY_SQLSERVER_DSN:?Set an empty database reserved for this test}" python3 -B tests/portable.py
)
```
