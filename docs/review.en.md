# Orbit engineering review

[简体中文](review.md) · **English**

[Feature comparison](comparison.en.md) · [Build and test](testing.en.md) · [CI results for this repository](https://github.com/smallpeanutbaby/Orbit/actions)

This page applies to Orbit 0.0.6. It explains how to verify the main features, which issues have been fixed, and what to confirm before production.

| Feature and review criteria | How to verify |
| --- | --- |
| Application profiles are isolated by cluster and namespace. Edits check a state tag. Only one of two applications competing for the same service can claim it. The graph displays declared direct relationships and removes unauthorized nodes and edges | [Applications guide](applications.en.md) · [Process tests](../tests/applications.py) |
| Services and configurations support SSE. Orbit rechecks permissions before pushing updates and releases directory leases on disconnect. A client-reported application ID is a filter and grants no additional access | [Subscriptions guide](streams.en.md) · [Live directory tests](../tests/streams.py) · [SDK reconnect tests](../tests/sdk.py) |
| Cloning checks the source version and target baseline and saves a proposal when approval is mandatory. Quotas cover creation, updates, imports, recovery, and rollout. When two nodes compete for the final slot, only one commits | [Accounting rules](capacity.en.md) · [Process tests](../tests/quota.py) |
| Consensus is optional. Stop the leader of a three-member group and verify the new term. Stop a second member and check for rollback. Restore a majority, hand off writer identity to an independent standby, and confirm rejection of the former holder | [Limits and procedure](consensus.en.md) · [Live failure drill](../tests/consensus.py) |
| SQL Server has dedicated handling for table creation, locking, updates, pagination, and identity column restoration. Changes to other database providers also require verifying that applications and quotas migrate with the snapshot | [SQL Server](sqlserver.en.md) · [Local Windows tests](../tests/sqlserver.ps1) · [Cross-database round trip](../tests/portable.py) |

Page results and counts stay consistent while rows are being added. SQL Server uses snapshot isolation for this, or serializable transactions if snapshot isolation is off. Deleting a namespace clears its quota. Loading legacy snapshots clears newer tables to avoid retaining applications or quotas from a previous snapshot. A local transaction can still fail after majority confirmation. Read the current state before retrying.

## Improved after 0.0.6

These issues exist in 0.0.6.

| Scenario | Change and verification |
| --- | --- |
| Releases in one namespace queued and were written one at a time. With 32 concurrent publishers, only about 180 releases per second finished, and most of the time went to waiting | Releases and deletions that arrive together are written in one transaction. Each release still has its own result, revision, history entry, and audit event. [Process test](../tests/cluster.py) · [Measurements](performance.en.md#merged-reads-and-releases) |
| Every configuration read and service query opened its own transaction. Under high concurrency, an external database completed only about half as many per second as now | Reads that arrive together share one transaction, and accounts and canary identities stay separate for each request. [Access test](../tests/security.py) |
| Every read used the database, which limited throughput when the same content was read often | Requests that accept content up to 1 second old are served from [node memory](architecture.en.md#reads-from-node-memory). Permissions are still checked every time. [Consistency test](../tests/caching.py) |
| One release took about 15 round trips to the database and one registration about 10, which was slow when the node was far from the database | The lock, the release policy, the database time, and the content to change come from one round trip, and writes that return nothing travel with the next query. On PostgreSQL the last writes travel with the commit. A release now takes 3 round trips and a registration 2 |

## Improved in 0.0.6

These issues exist in 0.0.5.

| Scenario | Change and verification |
| --- | --- |
| Registrations, updates and removals in one namespace queued and were written one at a time, so a large batch of starting instances waited for a long time. Each heartbeat also committed its own transaction | Writes that arrive together share one transaction, and each request still gets its own result. [Merging tests](../tests/Orbit.UnitTests/Application/Merging/MergedCallsTests.cs) · [Measurements](performance.en.md#merged-writes) |
| A subscription had to name each service or configuration, and later additions were not reported | You can [subscribe by pattern](streams.en.md#subscribe-to-many-services-or-configurations-by-pattern). Only content that the account can read is pushed, and permission changes take effect at once. [Process tests](../tests/streams.py) · [Tests for the four SDKs](../tests/sdks.py) |
| With MySQL, several namespaces imported configurations repeatedly at the same time. The statements that trim old versions occasionally waited for each other, and one of the requests returned 503. With little data, MySQL scans the versions of other configurations | The statement names the index of the configuration and locks only the versions it removes |

## Fixed in 0.0.5

These issues exist in 0.0.4.

| Scenario | Fix and verification |
| --- | --- |
| A service has thousands of instances and thousands of subscribers. After a node restarts, every connection comes back at once and receives the full list. With 3,000 instances, delivering all the lists took 10.9 seconds and slowed down heartbeats | The full list is compressed once and shared by all connections, subscription records and account queries are batched, and clients spread out their reconnects. The same test now takes 2.3 seconds and sends about one seventh of the data. [Streaming tests](../tests/streams.py) · [Measurements](performance.en.md#mass-reconnects-to-a-large-service) |
| With SQL Server, a read whose connection broke midway occasionally returned 500 instead of using the copy in memory | An error while disposing the transaction no longer hides the original network error. [Outage tests](../tests/outage.py) |
| During a planned change of the MySQL primary, a few writes happened to wait for each other. The old primary took 50 seconds to step down, and nothing could be released or registered | Waiting for a row lock is limited to 15 seconds, the same as the command timeout. A shorter limit set on the database still applies. [Measurements](performance.en.md#mysql-and-sql-server-failover) |
| When the connection broke during a database upgrade, the MySQL and SQL Server logs only said that the connection was closed | The log shows the original network error. Restarting continues the upgrade, and the data is not affected |
| Every start read all historical versions to confirm their encryption state. With MySQL, 600,000 versions, and an empty cache, this exceeded the 15-second limit and the node could not start | The check runs only when encryption is first enabled or the key changes, with a longer limit, and runs again if the last one did not finish. [Rotation tests](../tests/releases.py) · [Measurements](performance.en.md#large-data-sets) |
| The standby wrote row by row. With 600,000 versions, the import took five and a half minutes, so the snapshot was already older than the 5 minutes that promotion allows by default | One statement writes several rows. The same import now takes about one minute on PostgreSQL and three minutes on SQL Server. [Cross-database test](../tests/portable.py) · [Measurements](performance.en.md#large-data-sets) |
| When a request’s JSON contained the same field twice, the server used the last value. A gateway in front that checked the first value would let through content it was meant to block | The request returns 400 and is not executed. [Security tests](../tests/security.py) |
| Once configurations exceeded the limit of the in-memory copy, every release logged the same warning again | The warning repeats only when the number doubles |

## Fixed in 0.0.4

The following issues exist in 0.0.3.

| Scenario | Fix and verification |
| --- | --- |
| After a deeply nested XML document was published, every .NET application that read it exited with a stack overflow that cannot be caught | The server rejects XML nested more than 64 levels deep, and the .NET client checks before it reads. [Server tests](../tests/Orbit.UnitTests/Domain/Configuration/ConfigSyntaxTests.cs) · [Client tests](../tests/Orbit.UnitTests/Extensions/ConfigFormatTests.cs) |
| On PostgreSQL, a starting node paused writes on the other nodes, and some failed with 503 after a deadlock | A starting node looks up each index and creates only missing ones. [Cluster tests](../tests/cluster.py) · [Measurements](performance.en.md#interrupted-writes-while-a-node-starts) |
| On SQL Server, namespaces that published at the same time waited for each other, and most requests failed with 503 after a deadlock | Orbit names the index and locks only the matching rows, so namespaces no longer wait for each other. [Cluster tests](../tests/cluster.py) · [Measurements](performance.en.md#concurrent-writes-in-several-namespaces-on-sql-server) |
| When SQL Server stopped responding, reads waited about 20 seconds before using the copy in memory. If a connection dropped halfway, they returned 500 | Reads switch to the copy within 3 seconds, and a failed rollback no longer hides the original error. [Outage tests](../tests/outage.py) |
| Requests that declared an encoding other than UTF-8 returned 500. The sign-in endpoint exposed this without a password | They now return 415. [Security tests](../tests/security.py) |
| With SQLite, other users on the machine could open the database file without a password | New data and key directories are accessible only to the account that runs Orbit, and the log warns about existing directories that are too open. [Security tests](../tests/security.py) |

## Fixed in 0.0.3

The following issue exists in 0.0.2.

| Scenario | Fix and verification |
| --- | --- |
| If the database stopped responding just before it returned the current time and recovered after the lease had passed, healthy ephemeral instances were still treated as expired until clients registered again | Orbit now decides whether leases should pause after it has the database time. The [outage tests](../tests/outage.py) stall the database at exactly this query on PostgreSQL and MySQL |

## Fixed in 0.0.2

The following issues exist in 0.0.1. The load test in the first row ran for 8 seconds at 256 connections on one 4-core machine, and one of two backend instances was killed partway through. For the environment used to cut the network and power, see [Power loss and network partition tests](performance.en.md#power-loss-and-network-partitions).

| Scenario | Fix and verification |
| --- | --- |
| After a backend instance crashes, gateways keep forwarding to it until its lease expires. 18% of requests failed with YARP and 29% with Ocelot | A request that cannot connect moves to another instance, and the failed one is avoided for 10 seconds. Failures dropped to 0.05% and 0.14%, mostly requests already sent at the moment of the crash. [YARP tests](../tests/Orbit.GatewayTests/Yarp/YarpFailoverTests.cs) · [Ocelot tests](../tests/Orbit.GatewayTests/Ocelot/OcelotFailoverTests.cs) |
| A number released as text makes running applications throw every time they read the option | Each new revision is tried against the application's options before it takes effect. If one can no longer be created, the current values stay and an error is logged. [Unit tests](../tests/Orbit.UnitTests/Extensions/OptionsCheckTests.cs) · [Process test](../tests/hosting.py) |
| A cluster node that restarts right after a crash exits because its old lease has not expired. Without a restart policy it stays down | If the old record is no longer renewed, the node waits for it to expire and takes over. A name used by a running node is still rejected. [Cluster test](../tests/cluster.py) |
| When a datacenter was cut off or a backend server lost power, YARP waited 15 seconds for a connection, longer than the callers were willing to wait. 268 calls from one caller failed during a 60-second partition | Orbit clusters wait at most 3 seconds and then try another instance. 5 calls failed under the same conditions. [YARP tests](../tests/Orbit.GatewayTests/Yarp/YarpFailoverTests.cs) |
| After a database failover, it took more than 20 seconds for all instances to register again. Clients kept the previous addresses for only 10 seconds and then reported that no instance was available | Previous addresses are kept for 30 seconds after reconnecting, and requests move past instances that are gone. The error no longer occurred under the same conditions. [Power loss and network partition tests](performance.en.md#power-loss-and-network-partitions) |
| Without working DNS, every new PostgreSQL connection took about 12 seconds longer, and a node could fail to start. By default the driver tries Kerberos encryption first | This attempt is now off by default, and a new connection takes a few milliseconds. Set `GSS Encryption Mode` in the connection string if you need it. [Connection settings](../src/Orbit.Infrastructure/Database/DatabaseOptions.cs) |
| When a database outage lasted longer than the lease, instances that were still running expired together, and service lists were briefly empty after recovery | Leases pause while no node can renew them, and healthy instances get a full new lease after recovery. [Outage tests](../tests/outage.py) |
| With concurrent writes on SQL Server, reads deadlocked and ended subscriptions | Reads use snapshot isolation, and a deadlocked read is retried automatically. [How to turn it on](sqlserver.en.md#prepare-the-database) |
| After SQL Server recovered, the connection pool kept returning the earlier error for up to 60 seconds | This driver behavior is now off by default. [Connection settings](../src/Orbit.Infrastructure/Database/DatabaseOptions.cs) |

## Fixed before the first public release

The following issues were fixed before 0.0.1 was released. They stay here to explain where the tests come from. The tests cover specific states and failure sequences. They cannot establish correctness under every load, network condition, or deployment configuration.

### Clients, console, and proxies

| Scenario | Fix and verification |
| --- | --- |
| An operator changes the weight, invalidating the state tag. A managed instance expires after a renewal conflict | The server assigns an identifier at registration. After a conflict the client verifies ownership and uses a conditional update. The old process cannot renew or deregister a new instance at the same address. [Domain rules](../src/Orbit.Domain/Naming/InstancePatch.cs) · [Two-node scenario](../tests/sdk.py) |
| The page fits the item limit but the serialized import exceeds 1 MiB | The console recalculates size for the target namespace and request encoding and offers split downloads. Each file commits independently. [Boundary tests](../tests/config-transfer.test.cjs) |
| The overview showed only color bars, obscuring availability counts for multiple instances in one zone | Each cell shows available and total counts with details for individual addresses. Empty namespaces display available actions. [Matrix](../src/Orbit/wwwroot/overview.js) · [Tests](../tests/frontend-overview.test.cjs) |
| A single 500 or 429 on a heartbeat permanently stops the managed session, and the instance then expires | Rate limiting, shutdown, and server errors are retried with backoff on another node. Permission failures and conflicts still stop immediately. [Unit tests](../tests/Orbit.UnitTests/Client/ManagedServiceTests.cs) |
| After a namespace is deleted and recreated with the same name, new members can read the old configuration content | Deletion clears history and finished requests in the same transaction and keeps audit entries. [Cluster test](../tests/cluster.py) |
| A process that crashes and restarts at the same address gets 409 on registration until the old lease expires | `MaintainAsync` accepts a maximum wait. It registers after the old lease ends and never overwrites an active instance. [SDK guide](client.en.md) |
| A single 500 or 429 ends a subscription or polling loop, and gateways then clear their destinations and wait 5 seconds | Subscriptions use the same retry range as renewals and reconnect to another node with backoff. Permission failures and other 4xx responses still end them immediately. [Unit tests](../tests/Orbit.UnitTests/Client/StreamClientTests.cs) |
| The first configuration notification deletes a valid offline snapshot, so an application restarted during an outage cannot read its configuration | The snapshot stays when the revision matches and is discarded after an update or deletion. The example now reads with `ReadAsync` first. [Unit tests](../tests/Orbit.UnitTests/Client/SnapshotTests.cs) |
| Console sign-in returns 403 when a reverse proxy provides HTTPS, and everyone behind the same proxy shares one sign-in allowance | Once the proxy is registered, origin checks and limits use the browser's actual scheme and source IP. Unregistered forwarded headers are ignored. [Proxy tests](../tests/proxy.py) · [Setup](operations.en.md) |

### Permissions, recovery, and operations

| Issue | Fix | How to verify |
| --- | --- | --- |
| Shared team roles prevented fine-grained permissions and attribution | Personal and service accounts, grant versions, and permissions scoped by namespace, group, resource, and action. Administrators can rotate credentials, disable accounts, and revoke access to invalidate old tickets. Audit events record usernames | [Permission rules](../src/Orbit.Domain/Identity/Permissions.cs) · [Three-node permission tests](../tests/identity.py) |
| Configuration content appeared in the overview and history table by default | The overview reads metadata only. Content, history, exports, approval details, and watches require item-level authorization. An optional AES-GCM key ring supports legacy data migration and rotation | [Content protection](../src/Orbit.Infrastructure/Persistence/ConfigProtection.cs) · [Rotation and recycle bin](../tests/releases.py) |
| Clients could switch nodes but lacked a recovery path for primary failure | Readiness validates the real database session. Orbit exports consistent, encrypted snapshots per cluster. The standby continuously applies snapshots, rejects older versions, and refuses further overwrites after promotion. Operators must isolate the former primary | [Recovery into a separate database](../tests/recovery.py) · [Continuous replication](../tests/replication.py) · [Cross-database migration](../tests/portable.py) |
| The SDK lacked managed renewal and offline fallback and could mix clusters | The SDK can verify cluster identity before connecting. Managed registrations renew automatically, register again after expiration, and deregister. Service subscriptions return updated lists. Explicit fallback reads include a capture time and stale flag | [SDK](client.en.md) · [Node pauses and reconnection](../tests/sdk.py) · [Client unit tests](../tests/Orbit.UnitTests/Client) |
| Persistent instances lacked probes. Directory queries and periodic refresh were costly | Operators define probe targets and consecutive result thresholds. Service and configuration directories authorize, count, and paginate in SQL. Configuration pages read content on demand. Management pages use a smaller overview. Auto-refresh defaults to off | [Probe process](../src/Orbit/Hosting/ProbeWorker.cs) · [Configuration pagination](../src/Orbit/wwwroot/catalog.js) · [Load sample](performance.en.md) |
| Runtime metrics, tracing, and retirement of offline nodes were missing | Renewals look up members by composite primary key. Retirement and joining are mutually exclusive. Prometheus metrics, active alerts, alert rules, and request trace IDs are available | [Operations tests](../tests/operations.py) · [Collection settings](operations.en.md) |
| Legacy imports loaded everything at once. Schema checks and lease changes lacked a procedure | Batched import, migration steps, required column type checks, and offline lease changes. Cross-engine migration imports snapshots into a separate target database | [Upgrade checklist](upgrade.en.md) · [Historical data migration](../tests/migration.py) |
| Releases lacked review, canaries, and recovery. Audit exposed only the last 100 events | Approval and canary state transitions, format validation, bulk import and export, deletion recovery, and audit cursors. A change and its audit event commit together | [Release process](releases.en.md) · [Audit queries](../src/Orbit.Infrastructure/Persistence/AuditRepository.cs) |

### Concurrency and data consistency

| Reproduction | Expected behavior and changes |
| --- | --- |
| One database hosts a direct-publish cluster and a mandatory-approval cluster. An administrator switches from the former to the latter and writes directly | The write session checks [release policy and key fingerprint](../src/Orbit.Infrastructure/Schema/ClusterProfile.cs) while holding the target lock. A mismatch returns 409. Stop an active cluster before changing its policy |
| Another process replaces a registration and the original process sends an old heartbeat | Renewal checks `expectedState` under lock. Managed clients also use a registration ID to distinguish recreated instances with identical settings. Ordinary requests without a precondition retain their original behavior |
| A probe returns slowly while the instance is edited or recreated | Before saving a result, Orbit checks persistence, registration time, and the settings tag. Only health transitions generate audit events |
| Someone publishes configuration after page one of the audit log is read | The previous page's final event ID becomes an exclusive cursor. New events cannot cause duplicates on the next page. A cursor cannot restore data already removed by retention cleanup |
| A bulk import omits a revision for an existing configuration | A missing `expectedRevision` defaults to 0. An existing object causes 409 and rolls back the whole batch. Explicit overwrites require the target revision |
| The cache disk disappears while the client is running | Live reads still return data and fallback is disabled for that client. Write invalidation and cache file replacement are mutually exclusive so an older request cannot restore an invalidated file |
| The backup key is correct but a configuration content key is missing | Orbit checks keys and rotates them as needed inside the restore transaction and before promotion. Failure preserves the previous replication position. Promotion also checks cluster, leases, mode, and freshness |
| PostgreSQL receives writes after importing explicit primary keys | Sequence adjustment now runs at promotion so interrupted replication cannot change sequence state for the previous snapshot. Verification creates new configuration, request, and audit IDs |
| Read-only sessions could append release requests, and a query loading all content had no callers | Split [IReleaseQueries](../src/Orbit.Application/Configuration/IReleaseQueries.cs) from [IReleaseStore](../src/Orbit.Application/Configuration/IReleaseStore.cs). Exports paginate by permissions. Removed the original endpoint for loading all content |

## Production readiness criteria

- **Data isolation.** Authentication is on by default. Content encryption has to be turned on. In production, use separate key management, TLS, and access isolation. The fixed administrator has high privileges across the database. Content encryption excludes metadata, audit targets, legacy source tables, and export files.
- **Availability.** Cross-region recovery needs transport or shared storage that supports atomic file replacement. Elections and writer confirmation require an independent etcd voting group. Promoting a remote standby remains manual, while a primary and standby of the same database can [fail over automatically](operations.en.md#fail-over-the-database-automatically). Asynchronous replication can lose data. Before switching, isolate the previous primary, check replication lag, and reconcile missing revocations.
- **Load.** The overview and service details still aggregate instances by namespace. SSE and batch configuration watches share one change loop per node, so idle queries do not grow with the number of subscriptions. A commit in a namespace causes every subscribed target in that namespace to be reread. A namespace lock serializes writes in busy namespaces. A single-machine benchmark covered 5000 instances with 5000 subscriptions, and one service with 3000 instances. [Mass reconnections to large services](performance.en.md#known-limits) remain a bottleneck. Datacenter partitions and server power loss were [tested](performance.en.md#power-loss-and-network-partitions) in a simulation on one machine. A [3-hour business simulation](performance.en.md#three-hour-business-simulation) and [3-hour runs with injected faults](performance.en.md#long-runs-with-injected-faults) found no leaks or data errors, and no business request failed while Orbit or the database restarted. Verify capacity on separate servers, real cross-region networks, and several days of continuous operation in the target environment.
- **Migration.** Column existence and type checks cannot validate every index, constraint, or collation. Measure upgrade duration, peak memory, backup bandwidth, and rollback time separately for large databases. Interrupted legacy batch imports repeat uncommitted transactions.
- **Operations.** The repository provides metrics, collection rules, and tracing extension points. Operators supply alert routing, external trace collectors, and production database high availability. CI validates the image build and Compose configuration. Verify a running Compose deployment and cross-region traffic in the target environment.
