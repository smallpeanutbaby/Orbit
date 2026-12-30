# Write consensus and primary database handoff

[简体中文](consensus.md) · **English**

[Deployment settings](settings.en.md) · [Cluster architecture](architecture.en.md) · [Standby operations](recovery.en.md) · [Failure drill code](../tests/consensus.py)

By default, Orbit relies on transactions and row locks in a shared relational database. For independent arbitration of which database may accept writes, configure an independent etcd v3 voting group for the Orbit nodes in one cluster. Every Orbit endpoint can still accept requests. The etcd group handles Raft elections and verifies the writer's identity. Dapper handles application data in the relational database.

![Cluster nodes page with the etcd leader, term, members, and Orbit nodes](images/consensus.en.png)

## First-time setup

1. Prepare at least 3 voting members and enable the [etcd v3 JSON gateway](https://etcd.io/docs/v3.5/dev-guide/api_grpc_gateway/). Grant access to read the member list and status, read `/orbit/v1/writers/<ClusterId>`, and perform conditional writes to that key. Within one etcd group, assign a unique `ClusterId` to each independent application cluster.
2. Back up the application database, stop all existing nodes in the logical cluster, and wait for their leases to be released. Start one node and verify it before starting the others. Avoid mixing old binaries into the cluster during setup.
3. Use the same member list and authentication settings for all endpoints. The example reads the gateway authorization value from the runtime environment. Replace the hostnames with the deployment addresses and ensure the nodes trust the gateway certificates.

```bash
export Orbit__Consensus__Endpoints='https://voter-a.example.org:2379,https://voter-b.example.org:2379,https://voter-c.example.org:2379'
export Orbit__Consensus__Token="${ETCD_AUTH_TOKEN:?Set the gateway authorization value first}"
dotnet run -c Release --project src/Orbit
```

4. As an administrator, check voting members and write status under **Cluster nodes → Write consensus**. The HTTP endpoint is `GET /api/v1/consensus`. The `nodeId` identifies the Orbit endpoint, while `leaderId` and member IDs are strings returned by etcd. An online member has a reachable status endpoint. Successful writes also require a linearizable read, the correct holder identity, and majority confirmation at commit time.

**The binding persists.** Removing the environment variables or connecting to a different etcd group after setup prevents the node from starting. Replace expired gateway tokens through your deployment system and restart. Addresses must be HTTPS root URLs or loopback HTTP root URLs. Back up the voting group and application database. Never manually clear the writer key, duplicate a running primary's identity, or reduce the voting group without planning. After adding or replacing members at runtime, update the address list on every endpoint. Configure etcd history compaction and capacity alerts for the actual write volume.

## A successful application write

```mermaid
sequenceDiagram
    participant C as Client
    participant O as Orbit
    participant D as Shared database
    participant E as etcd voting group
    C->>O: Submit change with an expected revision
    O->>D: Update application and audit rows in a transaction
    O->>D: Lock the cluster writer identity
    O->>E: Compare the holder and write the identity
    alt Majority confirms and revision increases
        E-->>O: Confirmation number
        O->>D: Save the number in the same transaction and commit
        O-->>C: Success
    else No quorum or invalid identity
        O->>D: Roll back
        O-->>C: 503
    end
```

Every application write transaction, instance heartbeat, node renewal, and account change requires confirmation. Short-lived connection directory leases and maintenance tasks such as table creation run independently. Reads still use the relational database. Consensus adds network overhead and serializes commit confirmations within a cluster. Run load tests at the intended traffic level. A single gateway request has an 850 millisecond budget. One round takes at most 3 seconds. Elections can briefly cause 503 responses.

After a confirmation gets no majority response, later writes probe the voting group before taking a database lock. If it is still unavailable, they return 503 with `write_not_confirmed` and never hold the lock while waiting. Writes resume automatically once a probe succeeds. Each commit still needs the confirmation shown above.

The etcd key holds only a random primary database identifier. Configuration, accounts, and content stay out of the voting group. Every successful confirmation produces a new etcd revision even when the writer identifier stays the same. A failed SQL commit can leave an unused confirmation number. After a timeout, reread the target and revision before deciding whether to retry a write with an uncertain outcome.

## Handling failures

| Failure | Expected behavior and response |
| --- | --- |
| One voting member goes offline | The other two members of a three-member group can still form a majority. If the leader goes offline, wait for automatic re-election and check the term and actual writes |
| Loss of quorum | Writes requiring confirmation roll back. Restore a majority before retrying. The health check also returns 503 when failed node renewals exceed the timeout |
| Primary database failure | Isolate the old primary, wait for in-flight writes to finish, verify the snapshot timestamp, and manually promote the standby using the [switchover steps](recovery.en.md). The standby performs a compare-and-swap against the previous holder using its own candidate ID. After handoff, the old primary's next confirmation fails |
| Handoff confirmed but target commit fails | Keep both sides isolated and repeat promotion on the same standby with the same settings. The candidate ID remains in the target database. Do not recreate it |
| Old endpoint still serves reads | Remove it from the load balancer immediately to prevent stale reads. Operators must still stop writes, drain transactions, and isolate the old primary because previously confirmed transactions may still be waiting for local commit |

This mechanism leaves relational database promotion to operators and does not synchronously replicate application transactions between databases. Writes after the asynchronous snapshot can still be lost. Never duplicate a primary into two independently writable databases. Both copies would share the same holder identifier.

## Reproduce the drill in isolation

Build Release, set `ORBIT_ETCD` to the absolute path of a local etcd 3.5 server executable, and run `python3 tests/consensus.py`. The script uses only new loopback addresses and temporary SQLite files. It stops the leader, stops a second voter, restores one voter, creates an independent standby, and performs a handoff. Finally it asks the old primary to publish configuration and register a service. Both requests should return 503.
