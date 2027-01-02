# Testing Orbit

[简体中文](testing.md) · **English**

Run these commands from the repository root. Install the .NET 10 SDK, Python 3.10+, and Node.js 22+. Optionally install PyYAML to check the parsed OpenAPI document. Never run tests with a production connection string.

## Routine regression tests

```bash
python3 tests/verify.py
node --test tests/*.test.cjs
```

The first command clears external application and test database environment variables, builds in Release mode with locked dependencies, runs xUnit and architecture and protocol checks, then starts real processes. Each suite uses its own temporary directory and loopback ports. The run stops at the first failure. The second command checks console requests, text diffs, permission-based visibility, quick navigation, application sorting, configuration pagination, and [transfer sizes](../tests/config-transfer.test.cjs).

| Change | Start with | What to check |
| --- | --- | --- |
| Project boundaries, types, and comments | [architecture.py](../tests/architecture.py) | Project reference direction, direct dependencies, files, and namespaces |
| Request or response contracts | [openapi_contract.py](../tests/openapi_contract.py) · [integration.py](../tests/integration.py) | Paths, methods, component references, actual responses, and version conflicts |
| Domain rules and client behavior | [Orbit.UnitTests](../tests/Orbit.UnitTests) | Expiration boundaries, optimistic concurrency, approvals, grants, caching, and failover |
| Applications, dependencies, and configuration capacity | [applications.py](../tests/applications.py) · [quota.py](../tests/quota.py) | Conflicting associations, permission filtering, source and target revision checks, batch rollback, and quota accounting with encryption |
| Configuration search, bulk deletion, and descriptions | [catalog.py](../tests/catalog.py) | Identical results for plain and encrypted storage, no leaks from unreadable content, batches deleted completely or not at all, and descriptions kept by exports and clones |
| SSE subscriptions and watches | [streams.py](../tests/streams.py) · [sdk.py](../tests/sdk.py) | Cross-node events, pattern subscriptions, access revocation, disconnect cleanup, and SDK reconnection |
| Service settings and bulk changes | [services.py](../tests/services.py) | Batches that succeed or roll back as a whole, the same protection result in queries and pushes, permissions, and namespace deletion |
| DNS lookups | [resolver.py](../tests/resolver.py) | Both nodes answer with the same addresses, ports, and weights, long lists switch to TCP, malformed packets and exhausted connections do not affect normal queries, and answers continue during a database outage |
| Removal on disconnect | [connections.py](../tests/connections.py) · [hosting.py](../tests/hosting.py) | A crashed process is removed and reported to subscribers within seconds. Nothing is removed when a node stops, connections move, the database is down, or many connections close at once. An old connection has no effect after reconnecting or registering again |
| Reads from node memory | [caching.py](../tests/caching.py) | Reads from two nodes while writing. The same node returns new content at once, and the other is never more than 1 second behind. No old content after a lease expires, during a canary, after access is revoked, after the process was paused, or during a database outage |
| Database outage | [outage.py](../tests/outage.py) | Requires an external database. Reads from the copy while the database is disconnected or hangs, also under concurrent requests, 503 for missing keys, and current values after recovery. When three nodes lose the database, applications can still register, renew, and subscribe, silent instances are removed, everything is written back after recovery, and an isolated node stops answering. With that turned off, leases pause when no node can renew and keep running while another node works |
| Java, Go, Python, and Node.js SDKs | [sdks.py](../tests/sdks.py) | All four languages run the same commands. Checks reads and writes, canary labels, pattern subscriptions, renewal, failover, and copies |
| Long runs | [soak.py](../tests/soak.py) | Repeatedly stops nodes and the database. Checks that configuration never goes back, no notification is lost, no instance is wrongly removed, and memory does not grow |
| Write consensus | [consensus.py](../tests/consensus.py) | Supply etcd separately. Test actual elections, loss of quorum, recovery, rejection of writes by the former primary after handoff, and rejection of writes to a bound cluster from nodes without consensus |
| Migration and recovery | [migration.py](../tests/migration.py) · [recovery.py](../tests/recovery.py) · [replication.py](../tests/replication.py) | Incomplete legacy databases, deletions across batches, type drift, key mismatches, rollback on snapshot corruption, and writes after promotion |
| Startup and database readiness | [startup.py](../tests/startup.py) | Retries while the database comes online, and an immediate exit on a wrong password. Also tests a real connection when an external database is configured |
| Multi-process service registry | [cluster.py](../tests/cluster.py) | Cross-node renewal, concurrent writes against the same revision, individual results and history when many releases arrive together, cluster isolation, shutdown, and restart |
| Access control and hostile input | [security.py](../tests/security.py) | Every documented operation needs a token, scoped accounts cannot reach other resources or release requests in other namespaces, merged requests keep their own accounts, bad encodings, repeated fields and hostile documents, static files stay inside their directory, sign-in failure records, data directory permissions |
| Reverse proxy and sign-in origin | [proxy.py](../tests/proxy.py) | Same-origin checks, Secure cookies, per-client limits, forged forwarded headers, and invalid settings |
| Default authentication | [authentication.py](../tests/authentication.py) | Generated administrator password, matching username and password, several processes starting for the first time together, and startup limits for external databases and anonymous access |
| Identity and configuration controls | [identity.py](../tests/identity.py) · [releases.py](../tests/releases.py) | Session ticket revocation, grant-aware pagination, approval races, key rotation, and import rollback |
| Operations | [operations.py](../tests/operations.py) | Compact overview, audit cursors, HTTP, TCP, and MySQL health checks, traffic limits, runtime settings, alerts, node retirement, cross-cluster policies, and tracing |
| C# integration | [failover.py](../tests/failover.py) · [sdk.py](../tests/sdk.py) | Cold start, reconnection, instance recreation, and preservation of user edits. Tests that pause processes require POSIX signals |
| Generic host integration | [Extensions](../tests/Orbit.UnitTests/Extensions) · [hosting.py](../tests/hosting.py) | Content formats, live updates, deletion and invalid content, offline startup, registration tied to the host lifetime, and calls by service name with failover |
| NuGet and gateways | [packages.py](../tests/packages.py) · [Orbit.GatewayTests](../tests/Orbit.GatewayTests) · [gateways.py](../tests/gateways.py) | Build examples outside the repo using packages only, check scope filters, forward real requests, verify weighted traffic, and keep forwarding while disconnected |

Before running a suite on its own, build with `dotnet build Orbit.slnx -c Release`. Then run, for example, `python3 tests/operations.py` or `dotnet test tests/Orbit.UnitTests -c Release --no-build --filter FullyQualifiedName~Configuration`. Process tests use real clocks. On a busy machine, first check whether nodes started within the timeout budget. Relaxing assertions can hide functional failures.

## Additional environments

- [SQL Server](sqlserver.en.md). On Windows, run `pwsh -File tests/sqlserver.ps1`. It uses temporary LocalDB to verify a restore from SQLite and promotion before running the multi-process suites. LocalDB accepts only local pipe connections. To run the tests that interrupt the database, set `ORBIT_TEST_CONNECTION_STRING` to a full SQL Server.
- [etcd](consensus.en.md). Set `ORBIT_ETCD` to the local etcd server executable and run `python3 tests/consensus.py`. With `ORBIT_TEST_PROVIDER` set, it uses the external database and runs only the shared-database case. The default SQLite checks run without etcd.

## PostgreSQL and MySQL

The following example reads connection strings for dedicated test databases from the local environment. Regular multi-node tests leave their namespaces, accounts, and audit records in place. Checks for plaintext in the SQLite file run only in the default tests.

```bash
set -e
for provider in PostgreSQL MySQL
do
  export ORBIT_TEST_PROVIDER="$provider"
  if [ "$provider" = PostgreSQL ]; then
    export ORBIT_TEST_CONNECTION_STRING="${PG_TEST_DSN:?set a dedicated PostgreSQL database}"
  else
    export ORBIT_TEST_CONNECTION_STRING="${MYSQL_TEST_DSN:?set a dedicated MySQL database}"
  fi
  for suite in startup cluster identity releases services operations applications quota catalog streams outage
  do
    python3 "tests/$suite.py"
  done
done
unset ORBIT_TEST_PROVIDER ORBIT_TEST_CONNECTION_STRING
```

The [cross-database migration test](../tests/portable.py) requires **new, empty, dedicated** target databases. This example supplies two targets. You can also provide `ORBIT_TEST_FRESH_SQLSERVER`. The test applies a snapshot, promotes the target, and continues writing. Never reuse an existing application database. The test skips targets without explicit environment variables.

```bash
ORBIT_TEST_FRESH_POSTGRES="${PG_EMPTY_DSN:?set a fresh database}" \
ORBIT_TEST_FRESH_MYSQL="${MYSQL_EMPTY_DSN:?set a fresh database}" \
python3 tests/portable.py
```

The test moves configuration with Chinese characters and different line endings, deletion markers, pending requests, applications, capacity settings, and persistent instances from SQLite to PostgreSQL and then to MySQL. It applies the same snapshot repeatedly to each target and verifies that promotion succeeds, ephemeral instances stay behind, and new audit IDs and revisions continue to increase.

## SDKs for other languages

You need Python 3.9+, Node.js 18+, Go 1.21+, JDK 17+, and Maven. Build the server in Release mode first. Then run all languages, or name only some of them.

```bash
dotnet build src/Orbit -c Release
python3 tests/sdks.py
python3 tests/sdks.py python node
```

## Long runs

[soak.py](../tests/soak.py) keeps two nodes busy with reads, writes, watches, and heartbeats while it kills nodes and disconnects the database in turn. Reads alternate between the two nodes, and a read that is more than 1 second behind a write on the other node counts as a failure. It runs for 1 minute by default. Use `--minutes` for longer runs. Without an external database it uses SQLite and tests only node failures.

```bash
python3 tests/soak.py --minutes 60
```

## Console and operations acceptance checks

1. Follow the [quick start](quickstart.en.md). Disable an instance and verify that discovery returns an empty result. Change configuration and check that the watcher returns the new revision. Test refresh, namespace changes, and error messages.
2. Open two browser tabs with the same instance or configuration form. Submit a change in one tab, then submit the stale form in the other. The second request should return 409. Refresh to confirm that the first change remains.
3. Verify that a restricted account cannot access unrelated keys or namespaces. After approving a canary, compare ordinary reads with reads that include a client ID. Cancel the canary and verify that the stable version returns.
4. Pause one node. Observe its timeout, recovery, and client re-registration. Use a separate [recovery drill](recovery.en.md) to test database failure. Record the snapshot timestamp and the time when reads and writes resume separately.
5. Prepare healthy, disabled, zero-weight, and unhealthy instances in Overview. Check service distribution, the legend, and instance details. Register services with the same name in two groups and verify that selecting different service rows in the same zone shows the correct instances for each group.
6. In Applications, filter by team and switch to list view. Confirm that the results stay the same. Collapse the sidebar and refresh to verify that the layout persists. Switch to a mobile viewport and use the navigation drawer to open Configuration.
7. In Overview, switch between light and dark themes and refresh to check persistence. As a read-only user, press Ctrl+K and search for “Accounts & access”. Confirm the restricted page is absent. Disable browser storage and retry. Theme and view switching should still work.
8. Switch to English on the sign-in page. After signing in, check that the toolbar and navigation use English. Refresh to verify the language preference persists, then switch back to Chinese from the toolbar. With local storage disabled, language switching should still work on the current page.
9. Run a [local load test](performance.en.md) and compare latency and memory under the same workload. To simulate thousands of instances, run `python3 tests/fleet_load.py`. Neither replaces a capacity test in the target environment.

[GitHub Actions](../.github/workflows/verify.yml) also exercises three-node consensus, validates Compose, builds the container image, and runs PostgreSQL, MySQL, and SQL Server tests. Check the status of each commit for its individual results.

## Standalone checks

- `python3 tests/documentation.py` checks relative links, code blocks, versions in the guides, and screenshots without sending requests to external websites.
- `python3 tests/migration_load.py` creates 20,000 legacy configuration revisions locally. It uses only temporary directories. Duration depends on disk performance and concurrent workload.
- `promtool check rules deploy/prometheus/orbit.rules.yml` parses the seven alerting rules. `promtool test rules deploy/prometheus/orbit.rules.test.yml` uses sample data to check when the push and traffic alerts fire. Tune thresholds and notifications in the actual monitoring environment.
