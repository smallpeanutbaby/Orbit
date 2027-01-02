# Orbit 0.0.6 architecture and code guide

[简体中文](architecture.md) · **English**

[Home](../README.en.md) · [HTTP contract](api.en.md) · [Deployment settings](settings.en.md) · [Testing](testing.en.md) · [Engineering review](review.en.md)

Orbit runs service registration, configuration releases, account management, and cluster operations in a single ASP.NET Core process. Each process is one node. Nodes read committed state from a shared relational database. Callers use Orbit's HTTP API, with the browser console and .NET client using the same endpoints.

To change the code, start with the [request flow index](#request-flow-index) to find the entry point, use case, and repository. To assess the impact of a failure, see [cluster and data boundaries](#cluster-and-data-boundaries) and [tables and recovery scope](#tables-and-recovery-scope).

## Four main request paths

| Operation | Entry point and use case | Persistence and constraints |
| --- | --- | --- |
| Application profiles, topology, and details | [ApplicationEndpoints](../src/Orbit/Http/Applications/ApplicationEndpoints.cs) · [ApplicationCatalog](../src/Orbit.Application/Applications/ApplicationCatalog.cs) | [ApplicationRepository](../src/Orbit.Infrastructure/Applications/ApplicationRepository.cs) queries source tables in batches based on declared links. Application profiles do not copy configuration content |
| Cloning and quotas | [CatalogEndpoints](../src/Orbit/Http/Configuration/CatalogEndpoints.cs) · [ConfigManagement](../src/Orbit.Application/Configuration/ConfigManagement.cs) | [QuotaRepository](../src/Orbit.Infrastructure/Persistence/QuotaRepository.cs) updates usage in the transaction that writes the stable version. A clone reads its source version from a separate read-only snapshot |
| SSE and live subscriptions | [StreamEndpoints](../src/Orbit/Http/Streaming/StreamEndpoints.cs) · [ChangeFeed](../src/Orbit.Application/Streaming/ChangeFeed.cs) · [Subscriptions](../src/Orbit.Application/Streaming/Subscriptions.cs) | Each node runs one change loop per cluster, shared by SSE and long polling. [StreamStore](../src/Orbit.Infrastructure/Streaming/StreamStore.cs) holds short-lived connection records and renews them in batches. [FeedReader](../src/Orbit.Application/Streaming/FeedReader.cs) reads subscribed content by name and by [pattern](streams.en.md#subscribe-to-many-services-or-configurations-by-pattern). Slow consumers retain only the latest state |
| Writer verification | [IWriteConsensus](../src/Orbit.Application/Clusters/IWriteConsensus.cs) · [EtcdConsensus](../src/Orbit.Infrastructure/Consensus/EtcdConsensus.cs) | [ConsensusRepository](../src/Orbit.Infrastructure/Consensus/ConsensusRepository.cs) checks the target cluster binding, verifies the primary database identity before commit, and records an increasing confirmation number |

## Cluster and data boundaries

In this example the orders client can switch between two endpoints in the alpha cluster. The beta cluster shares the same database, with each cluster's data scoped by cluster ID. Snapshots export only the selected cluster.

```mermaid
flowchart TD
    A["Orders client"] --> A1["alpha-1"]
    A --> A2["alpha-2"]
    B["Inventory client"] --> B1["beta-1"]
    A1 --> DB[("Shared writable database")]
    A2 --> DB
    B1 --> DB
    DB --> W["Alpha snapshot writer"]
    W --> F["Encrypted snapshot file"]
    F --> S[("Dedicated alpha standby")]
```

| Scope | Lifetime and constraints |
| --- | --- |
| Server cluster `clusterId` | Determines data ownership. Nodes in a cluster use the same writable database and instance lease policy. An authenticated administrator can select other clusters in that database |
| Ingress node `nodeId` | Each process generates a session ID at startup. Endpoint identity, process metrics, and alerts always come from the node that received the request |
| Namespace `namespaceId` | Scopes services, configurations, release requests, and audit events. Most resource writes take a lock at this level |
| Group and resource name | `group + service` identifies a service, and `group + key` identifies a configuration. Services and configurations with identical names have separate grants |
| Instance endpoint | `zone + ip + port` identifies an instance within a service. Availability zones affect only endpoint selection |

Clusters sharing a database share its failure domain and trust the same administrators. For independent administration or failure isolation, separate databases, credentials, and keys. If a server node fails, clients can switch to another node in the same cluster. If the primary database goes down, all regular nodes lose access to operations that require it. The SDK can use timestamped stale snapshots within configured limits. To switch to a standby, isolate the old writer and explicitly promote the standby. See the [recovery guide](recovery.en.md).

## Project dependencies

Solid arrows show .NET project references. Dashed arrows show HTTP calls. The domain layer holds business rules. The application layer defines interfaces for the storage operations it needs. At startup the web host binds these interfaces to Dapper implementations.

```mermaid
flowchart TD
    Demo["DemoClient"] --> SDK["Orbit.Client"]
    Ext["Orbit.Extensions"] --> SDK
    Yarp["Orbit.Yarp"] --> SDK
    Ocelot["Orbit.Ocelot"] --> SDK
    SDK -.-> Host["Orbit"]
    UI["Web console"] -.-> Host
    Host --> Infra["Orbit.Infrastructure"]
    Host --> App["Orbit.Application"]
    Host --> Domain["Orbit.Domain"]
    Infra --> App
    Infra --> Domain
    App --> Domain
    Tests["Orbit.UnitTests"] --> SDK
    Tests --> Ext
    Tests --> App
    Tests --> Domain
```

| Directory | Responsibilities | Where to start |
| --- | --- | --- |
| [src/Orbit.Domain](../src/Orbit.Domain) | Instance identity and health, configuration syntax and revision checks, release states, and authorization rules | How the rules handle boundary values, repeated inputs, and missing resources |
| [src/Orbit.Application](../src/Orbit.Application) | Coordinates a use case, determines read and write scopes, orders operations within a transaction, and selects audit actions | Session and repository interfaces in [Abstractions](../src/Orbit.Application/Abstractions) |
| [src/Orbit.Infrastructure](../src/Orbit.Infrastructure) | Connections, Dapper SQL, database time and locking, content encryption, upgrades, and recovery | [Database](../src/Orbit.Infrastructure/Database), [Persistence](../src/Orbit.Infrastructure/Persistence), [Schema](../src/Orbit.Infrastructure/Schema), [Recovery](../src/Orbit.Infrastructure/Recovery) |
| [src/Orbit](../src/Orbit) | Web entry point, middleware, parameter binding, routing, hosted tasks, and static files | [Program.cs](../src/Orbit/Program.cs) and [ServiceRegistration.cs](../src/Orbit/Hosting/ServiceRegistration.cs) |
| [src/Orbit.Client](../src/Orbit.Client) | Standalone .NET SDK for node selection, managed lease renewal, subscriptions, and optional offline reads | [OrbitClient.cs](../src/Orbit.Client/OrbitClient.cs) and the [client guide](client.en.md) |
| [Orbit.Extensions](../src/Orbit.Extensions) | Optional adapter that provides `IConfiguration` sources, dependency injection, registration tied to the host lifetime, and `HttpClient` service discovery | [OrbitBuilder.cs](../src/Orbit.Extensions/OrbitBuilder.cs) and [hosting guide](hosting.en.md) |
| [Orbit.Yarp](../src/Orbit.Yarp) · [Orbit.Ocelot](../src/Orbit.Ocelot) | Optional adapters that apply SDK subscriptions to gateway destinations. Routing stays in the gateway | [Service scope](../src/Orbit.Client/Services/OrbitServiceTarget.cs) and [gateway examples](gateways.en.md) |
| [examples/DemoClient](../examples/DemoClient) | Runnable example of registration, reading configuration, and cleanup on exit | [Program.cs](../examples/DemoClient/Program.cs) |
| [tests](../tests) | xUnit tests, tests using real processes and databases, frontend tests, and contract checks | [Verification entry point](../tests/verify.py) and [test matrix](testing.en.md) |

[Directory.Build.props](../Directory.Build.props) sets the target framework, version, and build constraints. [Directory.Packages.props](../Directory.Packages.props) manages package versions. Each handwritten C# file declares one top-level type that matches the file name. Namespaces follow the directory layout. Public APIs generate XML documentation. [Architecture tests](../tests/architecture.py) check the solution, dependency direction, and source layout. [Contract tests](../tests/openapi_contract.py) compare registered routes with [OpenAPI](openapi.en.yaml). Transaction and concurrency behavior still requires testing against real databases.

## Request flow index

Read each row from left to right. Each module separates HTTP parameters, application use cases, and SQL into different files. Domain objects enforce the rules. Operations spanning modules share a database session.

| Scenario | HTTP or background entry point | Application and domain | Storage |
| --- | --- | --- | --- |
| Accounts and permissions | [Login](../src/Orbit/Security/AccountEndpoints.cs) · [Management](../src/Orbit/Security/AccountManagementEndpoints.cs) | [IdentityService](../src/Orbit.Application/Identity/IdentityService.cs) · [Permissions](../src/Orbit.Domain/Identity/Permissions.cs) | [IdentityStore](../src/Orbit.Infrastructure/Identity/IdentityStore.cs) |
| Registration, renewal, and discovery | [Instances](../src/Orbit/Http/Naming/InstanceEndpoints.cs) · [Services](../src/Orbit/Http/Naming/ServiceEndpoints.cs) | [Registry](../src/Orbit.Application/Naming/Registry.cs) · [Instance](../src/Orbit.Domain/Naming/Instance.cs) | [InstanceRepository](../src/Orbit.Infrastructure/Persistence/InstanceRepository.cs) |
| Persistent instance health checks | [ProbeWorker](../src/Orbit/Hosting/ProbeWorker.cs) · [ProbeTarget](../src/Orbit/Hosting/ProbeTarget.cs) | [HealthWindow](../src/Orbit.Domain/Naming/HealthWindow.cs) · [Registry](../src/Orbit.Application/Naming/Registry.cs) | [InstanceRepository](../src/Orbit.Infrastructure/Persistence/InstanceRepository.cs) |
| Publishing, restoring, and bulk changes | [Configuration](../src/Orbit/Http/Configuration/ConfigEndpoints.cs) · [Catalog](../src/Orbit/Http/Configuration/CatalogEndpoints.cs) | [ConfigurationCenter](../src/Orbit.Application/Configuration/ConfigurationCenter.cs) · [Change](../src/Orbit.Domain/Configuration/Change.cs) | [ConfigRepository](../src/Orbit.Infrastructure/Persistence/ConfigRepository.cs) |
| Approval and canary rollout | [Release requests](../src/Orbit/Http/Configuration/ReleaseEndpoints.cs) | [ReleaseService](../src/Orbit.Application/Configuration/ReleaseService.cs) · [ConfigRelease](../src/Orbit.Domain/Configuration/ConfigRelease.cs) | [ReleaseRepository](../src/Orbit.Infrastructure/Persistence/ReleaseRepository.cs) |
| Namespaces and overview | [Management](../src/Orbit/Http/Management/ManagementEndpoints.cs) | [NamespaceService](../src/Orbit.Application/Namespaces/NamespaceService.cs) · [ConsoleService](../src/Orbit.Application/Operations/ConsoleService.cs) | [NamespaceRepository](../src/Orbit.Infrastructure/Persistence/NamespaceRepository.cs) |
| Node renewal and retirement | [NodeWorker](../src/Orbit/Hosting/NodeWorker.cs) · [Operations](../src/Orbit/Http/Management/OperationsEndpoints.cs) | [ClusterManager](../src/Orbit.Application/Clusters/ClusterManager.cs) · [Member](../src/Orbit.Domain/Clusters/Member.cs) | [NodeRepository](../src/Orbit.Infrastructure/Persistence/NodeRepository.cs) |
| Audit pagination | [Operations](../src/Orbit/Http/Management/OperationsEndpoints.cs) | [AuditEntry](../src/Orbit.Domain/Auditing/AuditEntry.cs) · [IOperationsQueries](../src/Orbit.Application/Abstractions/IOperationsQueries.cs) | [AuditRepository](../src/Orbit.Infrastructure/Persistence/AuditRepository.cs) |

### How a request gets its identity

1. When trusted proxies are set, [TrustedProxyExtensions](../src/Orbit/Http/TrustedProxyExtensions.cs) first restores the browser's scheme and source IP. [RequestBoundary](../src/Orbit/Http/RequestBoundary.cs) then checks the connection source and same-origin requirements, then sets response headers and `X-Trace-Id`. If the response has not started, it converts business errors to Problem Details with an [error code](errors.en.md). [ErrorCode](../src/Orbit.Domain/Common/ErrorCode.cs) in the domain layer defines business codes, and [ApiErrorCode](../src/Orbit/Http/ApiErrorCode.cs) defines authentication and transport codes.
2. Once routing selects an endpoint, [ScopeMiddleware](../src/Orbit/Security/ScopeMiddleware.cs) checks route metadata. An explicit username and password take precedence over the cookie. Cookie-authenticated writes to protected resources require a console marker. For dynamic accounts, Orbit reloads grants from the ingress cluster on every request and checks that the login ticket matches the current account version.
3. After checking whether an administrator may switch clusters, the ingress node creates a `UserScope` for the target cluster and actual actor, with a separate `Permissions` object. Endpoints parse the resource key once and use it for authorization and execution. An account's highest role alone cannot authorize access to individual resources.
4. Bulk writes and watch requests check each item separately. The database filters service listings and paged configuration queries by visibility before counting results. The overview reads only configuration metadata, filters instances, configurations, and namespaces by permission, and loads nodes and audit events only for administrators.

A dedicated identity repository handles dynamic account creation, permission changes, and password changes. It looks up credentials by digest. Account profiles can be returned directly in management responses. Changes compare the current version and append audit records in the same transaction. Disabling an account or revoking a credential clears old credentials. Already authorized requests in flight may finish. See [identity and session lifecycle](identity.en.md).

## How configuration changes reach other nodes

Consider a cluster that allows direct publishing. A consumer holding revision 7 watches node B. The writer asks node A to update only if the current revision is 7. Both nodes see the same committed result through the database.

```mermaid
sequenceDiagram
    participant W as Writer
    participant A as Node A
    participant DB as Shared database
    participant B as Node B
    participant C as Consumer
    C->>B: Watch from revision 7
    B->>DB: Read current revision in a short transaction
    W->>A: Submit change expecting revision 7
    A->>DB: Lock namespace and read current revision
    alt Baseline has changed
        A-->>W: Return 409
    else Valid change
        A->>DB: Write revision and audit event in one transaction
        DB-->>A: Commit succeeds
        A-->>W: Return snapshot of this commit
        B->>DB: Read revision in a new transaction
        B-->>C: Return changed key and revision
        C->>B: Fetch content and apply it
    end
```

**Write conditions.** [Change](../src/Orbit.Domain/Configuration/Change.cs) checks the expected revision before validating size, format, and whether anything changed. Identical content and format preserve the revision. A deletion consumes one history slot. Clients see revision 0 for a missing key. A bulk import runs in one namespace and one transaction. Any failed item rolls back the entire import.

**Approval and canaries.** With mandatory approval enabled, direct changes are rejected. A request fixes the target key and baseline, which Orbit rechecks at approval and rollout. Authors cannot approve or roll out their own requests. Partial rollout requires an existing configuration. Reads and watches use the same [bucketing rule](../src/Orbit.Domain/Configuration/Canary.cs) and [priority order](../src/Orbit.Domain/Configuration/CanarySet.cs) to select a candidate. It first checks whether the client is among the [targeted IPs or labels](../src/Orbit.Domain/Configuration/CanaryTargets.cs), then assigns a bucket by configuration key and `clientId`. The canary cursor only indicates whether the value changed. Canceling a canary leaves the stable version untouched and may decrease the cursor. See [configuration releases](releases.en.md).

**Waiting and notification.** Watch requests share the [change loop](../src/Orbit.Application/Streaming/ClusterFeed.cs) with SSE and do not query the database on their own while waiting. At intervals of up to 400 milliseconds, the loop runs one query to compare the highest audit ID in each namespace. It then rereads only the subscribed keys in namespaces with new commits. A request covers at most 256 keys and lasts up to 30 seconds. Several changes may produce a single notification. After successfully applying the content, consumers should resume watching from the revision they actually read.

**Reads during a database outage.** Nodes with an external database check their [copy](../src/Orbit.Application/Outage/OutageMirror.cs) every 3 seconds and reread only the namespaces that have new commits. Reading one configuration still goes to the database first. The copy is used only if that fails or takes longer than 3 seconds. A configuration or password that is missing from the copy counts as a database outage. The copy exists only in memory, and encrypted content is decrypted only when it is used.

**Removal on disconnect.** [InstanceConnections](../src/Orbit.Application/Naming/InstanceConnections.cs) stores the ID of the latest connection of each instance. After a connection breaks, it waits briefly. In one transaction it then checks that the ID is unchanged and that no heartbeat arrived after the break, and only then removes the instance. Both times come from the database, so node clocks do not matter. A connection can only make removal earlier. The lease always decides whether an instance exists.

**Protection threshold.** Queries and subscriptions share [one filter](../src/Orbit.Application/Streaming/InstanceFilter.cs). It calculates the healthy share and decides whether to include unhealthy instances, so both always return the same result.

**Leases after a database outage.** Applications cannot renew during an outage. If leases kept running, all working instances would expire together when the database returns. When no node in the cluster has renewed for three heartbeat intervals, the [session](../src/Orbit.Infrastructure/Persistence/SqlSession.cs) does not count that time towards leases. The first node renewal after recovery restarts the lease of every ephemeral instance that was healthy before the outage. As long as one node can renew, leases run normally, because applications can switch to that node.

**Registration and discovery during a database outage.** Every second, a node reads registered instances into [memory](../src/Orbit.Application/Outage/RegistryCopy.cs) and rereads only the namespaces that have new commits. [RegistryOutage](../src/Orbit.Application/Outage/RegistryOutage.cs) decides what answers a request. It tries the database first and contacts the other nodes if that fails. Memory is used only when no node can reach the database, this node can reach a majority, and it has received the changes accepted by every node that is still online. Requests then run the same [application logic](../src/Orbit.Application/Naming/Registry.cs) as usual with a different [session](../src/Orbit.Application/Outage/RegistryCopySession.cs).

- Each change carries a time and a node identifier. For the same instance, the later change wins, and equal times are decided by the node identifier, so all nodes end up with the same result.
- Before it returns, a registration waits up to 1 second for the other nodes to receive it. The application can then find itself on any node.
- The first message contains the changes of the last few seconds before the outage. This also restores commits that were lost when the database failed over to a standby.
- After recovery, nodes [write the changes back in batches](../src/Orbit.Application/Outage/RegistryImport.cs) together with audit records. A change is skipped if the database already has a later one.

## Transactions, locks, and health

[OrbitStore](../src/Orbit.Infrastructure/Database/OrbitStore.cs) implements [IOrbitStore](../src/Orbit.Application/Abstractions/IOrbitStore.cs). Each read or write callback owns its connection and transaction. [SqlSessionContext](../src/Orbit.Infrastructure/Persistence/SqlSessionContext.cs) handles parameterized commands, timeouts, and cancellation. [SqlSession](../src/Orbit.Infrastructure/Persistence/SqlSession.cs) gives repositories a common database time and lease policy. After the callback finishes, the store commits before returning the result to its caller.

| Operation | Concurrency control | Reason |
| --- | --- | --- |
| Create or delete namespaces, modify configurations or release requests, register or deregister instances | Lock an `orbit_guards` row by cluster and namespace | Serializes creation even when the target is absent and prevents writes from interleaving with namespace emptiness checks |
| Join, renew, or retire a node and change accounts | Use the empty string as the scope of the cluster administration lock | Serializes changes from different nodes to the same cluster's administration records |
| Instance heartbeats | Lock only the instance rows and skip rows that another transaction holds | Frequent renewals avoid competing for the namespace lock with all other writes. Skipped instances wait on their own afterwards and do not delay the rest of the batch |
| Removal of expired instances and subscriptions | Find candidates without locking, then lock or delete them by primary key | Locks are taken in the same order as for renewals. Deleting by time locks the index first and also locks the neighboring live record, which deadlocks with heartbeats on MySQL |
| Writes on MySQL and SQL Server | Statements name the primary key or the record key index, so they lock only the matching rows | Both databases scan the whole table while it is small, and range locks on SQL Server also cover neighboring keys. Either way, writes in different namespaces would wait for each other and deadlock |
| Audit entries | Lock the row for the entry's namespace before assigning an ID. Account changes and node retirement write to `public` and take the cluster lock before the namespace lock | IDs within a namespace rise in commit order, so subscriptions can use the highest ID to detect new commits |
| Regular reads, total counts, and current pages | Repeatable read on PostgreSQL and MySQL, snapshot isolation on SQL Server (serializable if the database has it turned off), deferred read transactions on SQLite | Queries in one operation see a consistent snapshot |

PostgreSQL, MySQL, and SQL Server use read committed for resource writes and release explicit row locks at transaction end. SQLite acquires write access when the transaction starts, and writes within one process queue in arrival order. Writes to different keys in a busy namespace still queue. The overview skips configuration bodies but reads instances and configuration metadata for the namespace. Use paged endpoints for large queries. See [performance measurements](performance.en.md) for tested volumes.

- **Merged requests.** Requests of the same kind that arrive together pass through [MergedCalls](../src/Orbit.Application/Merging/MergedCalls.cs), which combines them into a batch and completes it in one transaction. While one batch is running, new requests join the next batch. An idle node starts at once and never waits to fill a batch. Each request still gets its own result, and a rejected request does not affect the others. A whole batch fails only when the database fails. See the [rules for each kind of request](#rules-for-merged-requests) and the [measured effect](performance.en.md#merged-reads-and-releases).
- **Fewer round trips.** A write transaction starts with one round trip that takes the lock and reads the release policy, the database time, and the instances or configurations to change. They are read after the lock is taken, so the result is the same as with separate queries. Writes that return nothing are held back and sent together with the next query or before the commit. On PostgreSQL without [write consensus](consensus.en.md), the last writes and the commit are also sent together, and nothing is committed if one of them fails. Publishing a configuration then takes 3 round trips to the database, a registration or heartbeat takes 2, and reading a configuration or querying a service takes 3. SQLite runs inside the process without round trips, so its reads are not combined and its writes are not held back.
- **Node leases.** Orbit reads the startup session by node key. It rejects an attempt to join under the name of a node that is still renewing its lease in the same cluster. A record that is no longer renewed was left by an abnormal exit, so the new process waits for it to expire and takes over. A process stops serving if another session replaces its own. On normal shutdown it tries to release the lease. After an abnormal exit the lease expires on database time. Administrators can explicitly retire offline records.
- **Ephemeral instances.** Reads calculate health and expiration immediately, without waiting for cleanup. Renewal, editing, and deregistration can verify the original settings with `expectedState`. The tag ignores timestamps and temporary health changes. Deleting and recreating an instance with the same settings can produce the same tag.
- **Persistent instances.** Operators can configure fixed targets that are checked over HTTP, TCP, or MySQL. Network requests hold no database transaction. Once consecutive successes or failures reach the threshold, Orbit rechecks the instance state before writing to avoid overwriting newer settings.

### Rules for merged requests

| Request | Which requests are merged | Batch limit | Batches at the same time |
| --- | --- | ---: | ---: |
| Heartbeat | Same cluster | 500 | 1 |
| Register, update, or remove an instance | Same namespace | 100 | 1 |
| Publish or delete a configuration | Same namespace | 100 | 1 |
| Read a configuration | Same cluster | 100 | 2 |
| Query a service | Same group in the same namespace | 200 | 2 |

- **The order does not change.** Writes are processed in the order they arrive. When one batch publishes the same configuration twice, the second release sees the result of the first, and each has its own revision, history entry, and audit event. A version conflict, an exceeded quota, or an active canary affects only the request concerned.
- **Merging never makes a read stale.** A batch starts its query only after all of its requests have arrived. Unless a request says it [accepts content from node memory](#reads-from-node-memory), a read that follows a successful release always returns the new version.
- **Permissions are checked before merging.** Every item in a batch keeps its own account and canary identity, and audit events are recorded under the right account.
- **Damaged data does not affect other requests.** When a configuration cannot be decrypted, the server repeats the batch one request at a time, and only the requests for that configuration fail. It does not repeat a batch after a lost connection, because the commit may already have taken effect.

### Reads from node memory

When reading a configuration or querying a service, the request header `Cache-Control: max-age=1` says that content up to 1 second old is acceptable. A node keeps recently read configurations and instance lists in [ReadCache](../src/Orbit.Application/Caching/ReadCache.cs) and answers such requests directly. Requests without the header still read the database.

| Situation | Handling |
| --- | --- |
| This node commits a change | The old content is dropped before the write returns, so later reads on the same node always get the new content |
| Another node commits a change | The node checks the highest audit ID every 0.4 seconds and drops only the configurations and services that changed |
| No check has succeeded for more than 1 second, for example during a database outage or after the process was paused or the machine suspended | Memory is not used and the request reads the database. A failed check drops everything |
| The database fails over to a replica that lacks the latest commits | The change seen by the last check no longer exists, so everything in the namespace is dropped. Results read from the old primary are not kept |
| A change arrives while the database is being read | The result is returned as usual but not kept |
| Instance leases | A list is used only until the first instance could miss its lease. Services with an unhealthy instance are not kept and read the database every time |
| Configurations with an active canary | Not kept. Every read is evaluated for the client concerned. A canary that has just started on another node can also take up to 1 second to be noticed |
| Accounts and permissions | Never served from memory. Every request queries the database, so revocation takes effect at once |
| Missing configurations and services without instances | Not kept, so new ones can be read at once |

- **SDKs avoid recent changes.** For 2 seconds after a write or a notification, an SDK does not send the header. Behind a load balancer, a client that is notified by one node and then reads from another still gets the announced version.
- **Time and size are limited.** An item stays for at most 10 seconds and is removed after one minute without reads. When memory exceeds [`Orbit__ReadCacheMb`](settings.en.md#reads-from-node-memory), the least recently read items go first. A node that nobody reads from in this way does not check the database.
- **Direct database edits are not noticed at once.** They leave no audit event, so the new content can take up to 10 seconds to appear. Renewals leave no audit event either, so `lastBeat` of an instance can be up to 10 seconds old, which does not affect its health.

## Tables and recovery scope

| Table | Data | Single-cluster snapshot |
| --- | --- | --- |
| `orbit_applications` | Application profiles, links, dependencies, and edit tags | Included |
| `orbit_quotas` | Namespaces with limits and current usage | Included |
| `orbit_services` | Protection threshold and description of a service | Included |
| `orbit_streams` | SSE and batch watch connection leases | Rebuilt when clients reconnect |
| `orbit_fences` | Consensus group, primary identity, and committed confirmation number | Included |
| `orbit_candidate` | Handoff identifier of the independent standby | Generated only by the standby |
| `orbit_profiles` | Approval mode and fingerprint of the current content key | Registered at cluster startup and checked on writes |
| `orbit_schema` | Completed migration steps | Created during target database initialization |
| `orbit_replica` | Database role, standby source, and last applied snapshot time | Managed by the target database |
| `orbit_clusters` | Cluster mode and ephemeral instance lease policy | Snapshot header used to check source and leases |
| `orbit_guards` | Lock rows by scope | Rebuilt on demand |
| `orbit_nodes` | Ingress address, startup session, last renewal, and timeout | New processes rejoin the cluster |
| `orbit_spaces` | Explicit namespaces and descriptions | Included |
| `orbit_hosts` | Services, endpoints, zones, weights, metadata, and last heartbeat | Persistent instances only |
| `orbit_versions` | Current configurations, history, and deletions | Included |
| `orbit_releases` | Requested content, baseline, percentage, targeted IPs and labels, priority, author, reviewer, and status | Included |
| `orbit_accounts` | Accounts, credential digests, session versions, grants, and assigned roles | Included |
| `orbit_roles` | Descriptions, grants, and versions of custom roles | Included |
| `orbit_events` | Actor, action, target, time, and ingress node | Included |

**Startup and upgrades.** [Migrator](../src/Orbit.Infrastructure/Schema/Migrator.cs) prepares the schema and checks the database role before accepting requests. SQLite serializes migrations using a write transaction. PostgreSQL uses a transaction-scoped advisory lock, MySQL a connection-scoped named lock, and SQL Server a transaction-scoped application lock. MySQL DDL commits implicitly, so table creation is repeatable. [SchemaCheck](../src/Orbit.Infrastructure/Schema/SchemaCheck.cs) checks required columns and types. Existing indexes, constraints, and data quality still need review.

**Legacy data and keys.** [LegacyImporter](../src/Orbit.Infrastructure/Schema/LegacyImporter.cs) reads legacy SQLite data in batches of 64 instances or 32 configuration revisions. Revisions import newest first. A recent deletion prevents older revisions from becoming current again. Legacy tables remain available for verification. Batches limit memory use within a single migration transaction. An interruption requires repeating uncommitted work. [ReleaseSchema](../src/Orbit.Infrastructure/Schema/ReleaseSchema.cs) migrates rows needing content key rotation in batches for the current cluster, preserving revision numbers.

**Snapshots and switchover.** [SnapshotWriter](../src/Orbit.Infrastructure/Recovery/SnapshotWriter.cs) streams one cluster from a consistent read snapshot and replaces the destination file after writing it to disk. [StandbyDatabase](../src/Orbit.Infrastructure/Recovery/StandbyDatabase.cs) applies the entire snapshot to a separate standby, records the timestamp, and rejects older snapshots. The standby stays outside the live node list. Commits after the last snapshot may be lost. Check snapshot freshness before switching. Rebuild ephemeral registrations and review account revocations afterward.

## Console, SDK, and runtime signals

The host ships the [console directory](../src/Orbit/wwwroot). `api.js` handles HTTP calls, `app.js` manages sessions and refreshes, and `views.js` and `editor.js` handle lists and editing. [overview.js](../src/Orbit/wwwroot/overview.js) computes service distribution and availability from one instance snapshot. The service list uses the same availability criteria. [applications.js](../src/Orbit/wwwroot/applications.js) manages the catalog, topology, and resource tabs. [relations.js](../src/Orbit/wwwroot/relations.js) edits associations.

The [overview](../src/Orbit/wwwroot/overview.js) shows only data visible to the current identity. Empty namespaces offer shortcuts to common actions.

[navigation.js](../src/Orbit/wwwroot/navigation.js) uses the visible navigation for quick jumps and handles theme switching. `i18n.js` and `messages.en.js` support switching between Chinese and English. The browser saves layout, theme, and language preferences, storing the selected language under `orbit.ui.language`. `accounts.js`, `releases.js`, and `operations.js` handle accounts, releases, and operations respectively. Auto-refresh checks every 5 seconds and pauses when the tab is in the background, a dialog is open, or a request is pending. Frontend permissions control visible actions. The server independently authorizes requests. The console uses `errors.en.js` to translate server errors and alerts without changing the HTTP contract.

[OrbitTransport](../src/Orbit.Client/Http/OrbitTransport.cs) can check the ingress cluster before sending a request. Ordinary GET requests and instance renewals can switch endpoints on transient failures. The SDK does not automatically replay ordinary writes it has already sent. [Managed registration](../src/Orbit.Client/Services/ServiceRegistration.cs) renews at the returned interval and registers again after confirming lease loss. For service subscriptions, `SubscribeAsync` polls discovery results, while `StreamAsync` receives the latest snapshot over SSE and reconnects after disconnection. With [local snapshots](../src/Orbit.Client/Snapshots) enabled, fallback reads return `IsStale` and `CapturedAt` so the caller can decide whether to use the data.

`/health/live` only confirms that the process responds, and `/health/read` confirms that it can serve configuration. `/health` checks the age of the process's last successful renewal, database ownership of the node session, and lease validity. [RuntimeMetrics](../src/Orbit.Application/Operations/RuntimeMetrics.cs) provides in-process counters, latency distributions, and an ActivitySource named `Orbit`. Only administrators can access [Prometheus metrics](../src/Orbit/Http/Management/Prometheus.cs) and current alerts. See [operations](operations.en.md) for collection and troubleshooting.
