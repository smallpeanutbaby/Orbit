# Local performance baseline

[简体中文](performance.md) · **English**

[Small benchmark](../tests/load.py) · [Fleet benchmark](../tests/fleet_load.py) · [Testing guide](testing.en.md) · [Monitoring and operations](operations.en.md)

The results of the [small benchmark](#small-benchmark-results) and the [benchmark with thousands of instances](#results-for-006) come from Orbit 0.0.6. [Merged reads and releases](#merged-reads-and-releases), [reads served from node memory](#reads-served-from-node-memory), and [fewer write round trips](#fewer-write-round-trips) come from 0.0.7. The 3-hour [long run](#long-run) used 0.0.5. The power loss and network partition tests and the earlier long runs were completed before 0.0.2 was released. Before-and-after comparisons were measured when each change was made.

## Repeat the benchmark

Run these commands from the repository root with the .NET 10 SDK and Python 3.10 or later. The script starts a real Release server on a random loopback port with a dedicated temporary SQLite file, then cleans up on exit. It accepts no server address, ignores external test database settings, and prints JSON to the terminal.

```sh
dotnet restore Orbit.slnx --locked-mode -m:1
dotnet build Orbit.slnx -c Release --no-restore -m:1
python3 -B tests/load.py --instances 80 --watchers 20 --rounds 5
```

## Small benchmark results

The test ran Orbit 0.0.6 on 2027-01-01 in a shared 4-core Linux x86_64 environment using Python 3.13. The client and server shared one host. Samples exclude registration, initial discovery, initial configuration, and one warm-up watch. The **2.793-second** measurement window includes synchronization between rounds and metrics collection. The test ran three times in a row. The results below are from the second run, and the other two were close to it.

- One namespace, one service, four availability zones, and 80 persistent instances. Every discovery request checked the number of instances returned.
- Each round started 20 long polls, two readers, and one writer concurrently. Each reader alternated between 10 discovery requests and 10 configuration reads. The writer updated another configuration key 20 times in succession.
- In each round, the test started the watch threads, waited 500 milliseconds, sampled metrics once, and submitted a revision-checked update. The 5 rounds produced 100 matching change notifications. The change in the server error count was 0.

### Client latency

All figures are in milliseconds. The test used a monotonic clock, sorted samples by duration, and rounded percentile ranks up to the next whole position. Client timing includes Python request construction, local connection setup, HTTP transmission and reception, and JSON parsing.

| Operation | Samples | p50 | p95 | p99 |
| --- | ---: | ---: | ---: | ---: |
| Discover 80 instances | 100 | 9.873 | 48.863 | 72.881 |
| Read configuration | 100 | 7.678 | 18.327 | 47.185 |
| Publish configuration | 105 | 8.718 | 49.437 | 53.649 |
| Start of long poll to notification | 100 | 523.286 | 578.342 | 581.994 |
| Start of publication to notification at each watcher | 100 | 14.312 | 31.264 | 31.886 |

The last two rows measure the same notifications. Total long-poll time includes the deliberate wait before publishing. Notification latency starts when the client submits the write and includes the write itself.

### Process and storage

At `/metrics`, the `orbit_memory_bytes` gauge reports the server process working set. It measured **107.84 MiB** after warm-up. The sample maximum and final measurement were both **140.34 MiB**. Sampling occurred once before publishing in each round and once after all tasks completed. Brief memory peaks between samples may have gone unobserved.

The table below uses the difference between cumulative Prometheus histograms before and after the run. Times are in milliseconds. The mean divides cumulative duration by count. The percentile columns show only the upper bound of the corresponding bucket.

| Metric | Count | Mean | p50 upper bound | p95 upper bound | p99 upper bound |
| --- | ---: | ---: | ---: | ---: | ---: |
| `orbit_connection_seconds` | 385 | 0.008 | 1 | 1 | 1 |
| `orbit_database_seconds` | 385 | 0.979 | 1 | 5 | 10 |
| `orbit_watch_seconds` | 100 | 485.261 | 500 | 1000 | 1000 |

Connection timing covers the driver's `OpenAsync`, including any time waiting for the pool and opening the connection. Current instrumentation cannot isolate pool wait time. Database samples include server background tasks and repeated watch queries. These results describe only this local SQLite workload. They cannot predict PostgreSQL, MySQL, multi-node performance, or peak production capacity.

## Benchmark with thousands of instances

In [`tests/fleet_load.py`](../tests/fleet_load.py), every simulated instance uses its own connection and sends a heartbeat every 5 seconds. Every subscriber watches one service over SSE. The script measures registration, subscription setup, steady operation, a rolling deployment, and the maximum heartbeat rate. The rolling deployment replaces a share of the instances within 15 seconds and records how long each subscriber takes to see the new ones. The script starts only local processes and requires Linux.

```sh
python3 -B tests/fleet_load.py --instances 1000 --services 100 --subscribers 1000
```

It uses a temporary SQLite database by default. For an external database, set `ORBIT_TEST_PROVIDER` and `ORBIT_TEST_CONNECTION_STRING`, and point them only to a dedicated empty database. `--nodes 2` starts two nodes. `--crash 10` stops heartbeats for a tenth of the instances and checks the cleanup. Subscribers receive only the instances that changed, as the SDK does. Add `--full` to receive the complete list every time. `--reconnect` drops all subscriptions at once and measures how they return. `--plain` receives uncompressed content.

### Results for 0.0.6

The test ran Orbit 0.0.6 on 2027-01-01 with Python 3.13, PostgreSQL 17, MySQL 8.4, and SQL Server 2022. The load generator, one Orbit node, and the database shared one 4-core Linux cloud machine, so separate machines should do better. The PostgreSQL connection pool was limited to 40. SQL Server ran in a Linux container limited to 4 GB of memory, with snapshot isolation turned on. The steady phase started after a 12-second warm-up. Every service had 10 instances, except in the three rows where all instances belong to one service. The rolling deployment replaced 10% of the instances unless noted. Latencies are in milliseconds and list p50, p95, and p99.

| Database | Instances / services / subscribers | Registrations per second | Steady heartbeat | Rolling deployment notification | Maximum heartbeats per second | Peak memory |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| PostgreSQL | 1000 / 100 / 1000 | 1325 | 3 / 5 / 6 | 59 / 69 / 74 | 8376 | 258 MiB |
| PostgreSQL | 5000 / 500 / 5000 | 2125 | 3 / 6 / 43 | 53 / 95 / 168 | 7034 | 622 MiB |
| PostgreSQL | 10000 / 1000 / 9000 | 2067 | 4 / 16 / 94 | 144 / 291 / 513 | 4198 | 1266 MiB |
| PostgreSQL | 1000 / 1 / 1000 | 1460 | 3 / 5 / 8 | 77 / 88 / 94 | 9168 | 279 MiB |
| PostgreSQL, 2% replaced | 3000 / 1 / 3000 | 1818 | 3 / 4 / 9 | 142 / 176 / 200 | 8232 | 555 MiB |
| MySQL | 1000 / 100 / 1000 | 1902 | 4 / 5 / 14 | 60 / 64 / 68 | 8245 | 286 MiB |
| MySQL | 5000 / 500 / 5000 | 2280 | 4 / 7 / 40 | 63 / 107 / 274 | 7136 | 632 MiB |
| MySQL | 10000 / 1000 / 9000 | 2212 | 5 / 29 / 123 | 312 / 786 / 1289 | 2861 | 1133 MiB |
| SQLite | 1000 / 100 / 1000 | 1304 | 2 / 3 / 5 | 60 / 70 / 107 | 16480 | 253 MiB |
| SQLite | 5000 / 500 / 5000 | 1420 | 2 / 9 / 75 | 65 / 95 / 120 | 12854 | 650 MiB |
| SQLite | 10000 / 1000 / 9000 | 1359 | 1 / 54 / 112 | 172 / 276 / 365 | 7652 | 1492 MiB |
| SQL Server | 1000 / 100 / 1000 | 387 | 4 / 8 / 44 | 65 / 77 / 218 | 5829 | 255 MiB |
| SQL Server | 1000 / 1 / 1000 | 500 | 4 / 7 / 39 | 80 / 130 / 310 | 5735 | 297 MiB |
| SQL Server | 2000 / 200 / 2000 | 675 | 4 / 13 / 51 | 54 / 135 / 369 | 5697 | 336 MiB |
| SQL Server | 3000 / 300 / 3000 | 581 | 5 / 9 / 30 | 60 / 99 / 254 | 5190 | 500 MiB |
| SQL Server | 5000 / 500 / 5000 | 993 | 5 / 11 / 37 | 113 / 194 / 321 | 4905 | 672 MiB |
| SQL Server | 10000 / 1000 / 9000 | 637 | 12 / 43 / 77 | 443 / 793 / 998 | 2362 | 1082 MiB |

No run had a failed request, dropped a subscription, missed a change, or marked a running instance as unhealthy. In a separate run, 10% of 1000 instances stopped sending heartbeats. After 34 seconds, discovery had removed only those instances.

- **Do not compare with earlier tables.** The cloud machine was faster this time. On SQL Server, the same loads with 0.0.5 also ran 20% to 30% faster than before. For the difference between versions, see the [comparison](#006-compared-with-005) below. In production, use machines with guaranteed processor capacity and keep at least twice what you need.
- **Scale.** All four databases handled 10000 instances without a failed request or a misjudged instance. PostgreSQL ran three times at this size, and the table shows the middle run. During the rolling deployment, the load generator, the node, and the database together used about 3 of the 4 cores. Put the database on its own machine in production.
- **Many subscribers at once.** When 9000 subscribers connected at the same time, all were served in about 5 seconds on PostgreSQL and MySQL, 8 on SQLite, and 13 on SQL Server. Heartbeats also waited in line during that time, with a p95 of 3.2 to 3.7 seconds, and then returned to normal. No instance was misjudged.
- **Two nodes.** The 5000 instances and 5000 subscriptions on PostgreSQL were split across two nodes for two runs. The p95 of rolling deployment notifications was 138 and 143 milliseconds, and the peak rate was 6955 and 7403 heartbeats per second. No request failed and no instance was misjudged. Both nodes shared one machine with the database, so this shows only that several nodes work together, not how performance scales.
- **SQL Server.** With up to 5000 instances, it handled about 5000 to 5800 heartbeats per second, about two thirds of PostgreSQL. With 10000 instances, the p95 of rolling deployment notifications was about 0.8 seconds.

### 0.0.7 compared with 0.0.6

On 2027-01-02, both versions ran three alternating rounds each on one 4-core Linux cloud machine. The table shows the median in requests per second. The load generator, the node, and PostgreSQL 16 shared the machine, with a pool limit of 40. Each version used a service account and its own Java SDK. 32 threads sent the same kind of request without pause, measured after a warm-up.

| Operation | 0.0.6 | 0.0.7 | Ratio |
| --- | ---: | ---: | ---: |
| Read configuration, 1 KB | 3040 | 12324 | 4.1 |
| Query service, 10 instances | 3469 | 10504 | 3.0 |
| Publish configuration, different keys | 176 | 2397 | 13.6 |
| Register, then remove | 1222 | 1677 | 1.4 |

Every request succeeded. Configuration reads and service queries reach these results only when both the server and the SDK are upgraded. For the effect of each change, see [merged reads and releases](#merged-reads-and-releases), [reads served from node memory](#reads-served-from-node-memory), and [fewer write round trips](#fewer-write-round-trips).

### 0.0.6 compared with 0.0.5

The speed of the cloud machine was unstable, so numbers measured at different times cannot be compared. Both versions therefore ran the same load in turn on one machine for three rounds. The order alternated, and every run started with a new empty database. The load was 3000 instances, 300 services, and 3000 subscribers on one node, with a 10-second warm-up. The table shows the median of the three rounds, with 0.0.5 on the left and 0.0.6 on the right.

| Database | Registrations per second | Maximum heartbeats per second | Steady transactions per second | Steady heartbeat p50, ms | Rolling deployment notification p95, ms |
| --- | ---: | ---: | ---: | ---: | ---: |
| PostgreSQL | 328 → 2085 | 3121 → 8156 | 604 → 480 | 2.7 → 2.9 | 70 → 70 |
| MySQL | 340 → 2346 | 2617 → 7822 | 604 → 445 | 2.9 → 3.5 | 78 → 70 |
| SQLite | 972 → 1452 | 2845 → 15344 | 604 → 549 | 1.6 → 1.6 | 74 → 72 |
| SQL Server | 243 → 595 | 1463 → 5218 | 605 → 347 | 4.4 → 4.8 | 244 → 112 |

The gains come from [merged writes](#merged-writes). The more requests arrive together, the more are merged. In steady operation requests are spread out and a batch holds only one or two, so the node uses about as much processor time as 0.0.5 while the database has less to do. With an external database, a single heartbeat takes 0.2 to 0.6 milliseconds longer because it may wait for the previous batch. SQLite did not change. No round had a failed request or a misjudged instance.

The difference grows with size. On the same day, 10000 instances and 9000 subscribers ran on PostgreSQL, once with 0.0.5 and three times with 0.0.6. The p95 of rolling deployment notifications fell from 1124 to between 269 and 303 milliseconds, and connecting all subscribers took about 5 seconds instead of 17. On SQL Server with 5000 instances, the p95 of rolling deployment notifications fell from 1920 to 194 milliseconds, with one run per version.

### Known limits

- **First list of a large service.** Every new connection receives the complete list once. From 0.0.5, the SDKs receive a compressed list and spread out their reconnects. See [Mass reconnects to a large service](#mass-reconnects-to-a-large-service). Your own client still gets uncompressed content if it does not send `Accept-Encoding: gzip`.
- **Clients without incremental updates.** If your own client does not pass `incremental=true`, every change to a large service still sends the complete list. See [Incremental updates for large services](#incremental-updates-for-large-services).
- **SQLite writes.** SQLite allows only one writer at a time, so registrations, heartbeats, configuration changes, and new subscriptions wait in line. When 5000 subscribers connected at the same time, the heartbeat p99 was about 0.8 seconds and returned to normal once the backlog was cleared. Use an external database if you need several machines or failover.
- **Connections.** Each node's connection pool allows up to 100 connections by default, while PostgreSQL allows only 100 in total. When connections run out, requests return 503, and instances expire if that lasts too long. [Limit the pool](operations.en.md#set-the-database-connection-pool) when you run several nodes.

### Merged writes

Previously, every heartbeat, registration, and removal committed its own transaction. Registrations in one namespace also queued for the write lock, so a large batch of starting instances was written one by one. Version 0.0.6 merges requests that arrive together into one transaction. Each request still gets its own result, and an idle node writes at once instead of waiting to fill a batch. The [architecture guide](architecture.en.md#transactions-locks-and-health) describes the rules, and [0.0.6 compared with 0.0.5](#006-compared-with-005) shows the effect.

A merged transaction locks several instances. With few instances, MySQL and SQL Server scan the whole table to find them, so several batches would wait for each other and deadlock. These statements therefore name the index. The [concurrency test](../tests/cluster.py) ran repeatedly on both databases without another deadlock.

### Merged reads and releases

Version 0.0.6 merges only heartbeats and registrations. Releases were still committed one at a time, and releases in one namespace waited in line. Every configuration read and service query opened its own transaction. Version 0.0.7 merges these requests too, and each write needs fewer round trips to the database. See the [rules](architecture.en.md#rules-for-merged-requests) in the architecture guide.

The comparison ran on 2027-01-02 on a 4-core Linux cloud machine. The load generator, the Orbit nodes, and the database shared the machine, and each node's connection pool was limited to 40. Every run started with a new empty database, and the two versions alternated. Unless noted, one node was running. In the tables, 0.0.6 is on the left and the changed version on the right.

**Peak throughput.** 32 threads sent the same kind of request without pause, measured after a warm-up, in requests per second. PostgreSQL shows the median of three rounds. The others show the mean of two.

| Database | Read configuration | Query service | Publish configuration | Register, then remove |
| --- | ---: | ---: | ---: | ---: |
| PostgreSQL | 3546 → 6995 | 3775 → 7030 | 176 → 1321 | 1208 → 1692 |
| MySQL | 2061 → 4581 | 2310 → 4911 | 145 → 1583 | 1085 → 1239 |
| SQL Server | 1104 → 2852 | 1210 → 3393 | 94 → 685 | 645 → 643 |
| SQLite | 9526 → 10066 | 7720 → 8801 | 1269 → 3593 | 2443 → 2413 |

On PostgreSQL, the p50 of a release fell from 182 to 24 milliseconds and the p50 of a configuration read from 8.6 to 4.4. Node memory did not change noticeably.

The table uses the administrator token, which is checked without the database. Applications use service accounts, which are checked in the database on every request so that a revoked account stops working at once. With a service account, the peak throughput of configuration reads and service queries is about 30% lower. The mixed load below uses a service account.

**Mixed load.** 3000 instances sent a heartbeat every 5 seconds, and 3000 subscribers received pushes. Every second there were 400 configuration reads, 400 service queries, and 20 releases. Another 300 applications subscribed to a configuration and read it as soon as they were notified. Once this was steady, a pipeline published 3000 configurations in one namespace with 64 concurrent requests. The table shows that period. Latencies are in milliseconds and start at the time each request was due. PostgreSQL with one node shows the median of three rounds. The others ran once.

| Database | Publish 3000 configurations, seconds | Read configuration, p95 | Heartbeat p95 | Release until the application reads it, p95 |
| --- | ---: | ---: | ---: | ---: |
| PostgreSQL | 17.7 → 1.5 | 257 → 41 | 344 → 47 | 1110 → 152 |
| PostgreSQL, two nodes | 30.3 → 2.6 | 62 → 56 | 73 → 58 | 872 → 178 |
| MySQL | 36.4 → 2.8 | 555 → 63 | 759 → 68 | 2477 → 243 |
| SQL Server | 61.9 → 8.3 | 19340 → 84 | 1565 → 90 | 18923 → 651 |
| SQLite | 3.8 → 1.1 | 7.6 → 23 | 178 → 55 | 174 → 97 |

No round had a failed request, marked a running instance as unhealthy, or read an old configuration.

- **A bulk release no longer slows down other requests.** In 0.0.6, every waiting release held a database connection. The 64 concurrent releases exceeded the pool limit, so reads and heartbeats had to wait as well. Merged releases use one connection. Two nodes received 32 concurrent releases each and did not fill their pools, so reads were not affected there even before.
- **Reads on SQLite are slightly slower.** The bulk release finishes in less time and keeps the processor busier, so the p95 of a read rose from 7.6 to 23 milliseconds until it was done.
- **Steady operation did not change.** When requests are spread out, a batch usually holds only one or two, and latency and processor time are close to 0.0.6.
- **Registrations on SQL Server are not faster.** The writes of a batch form one command, and SQL Server compiles it again when the batch size changes. The p95 of a registration rose from 58 to 84 milliseconds. Fewer round trips matter more when the database runs on another machine. With a 1-millisecond round trip, registrations were 22% faster and releases 30% faster.

**Many instances.** The changed version was measured again with `fleet_load.py` under the same conditions as the [results for 0.0.6](#results-for-006), with one run each. No request failed, and no subscription was dropped, no change missed, and no instance misjudged.

| Database | Instances / services / subscribers | Registrations per second | Steady heartbeat | Rolling deployment notification | Maximum heartbeats per second | Peak memory |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| PostgreSQL | 5000 / 500 / 5000 | 1950 | 4 / 7 / 48 | 54 / 99 / 213 | 5885 | 625 MiB |
| PostgreSQL, two nodes | 5000 / 500 / 5000 | 1927 | 4 / 7 / 62 | 52 / 132 / 201 | 7085 | 438 MiB |
| PostgreSQL | 10000 / 1000 / 9000 | 2092 | 5 / 30 / 101 | 149 / 315 / 448 | 3963 | 1212 MiB |
| MySQL | 10000 / 1000 / 9000 | 1728 | 9 / 43 / 129 | 253 / 535 / 825 | 2976 | 1530 MiB |
| SQLite | 10000 / 1000 / 9000 | 1496 | 2 / 62 / 123 | 168 / 336 / 393 | 5298 | 1313 MiB |
| SQL Server | 10000 / 1000 / 9000 | 811 | 13 / 78 / 137 | 359 / 724 / 996 | 2136 | 1172 MiB |

The cloud machine was slower this time, so do not compare these numbers with the 0.0.6 table. Both versions also ran three alternating rounds with 3000 instances. The maximum heartbeats per second were 14137 and 13453 on SQLite, and 6157 and 5985 on PostgreSQL. This is normal variation, so heartbeats are neither faster nor slower.

### Reads served from node memory

Version 0.0.7 can serve configuration reads and service queries from [node memory](architecture.en.md#reads-from-node-memory). On 2027-01-02, on the cloud machine described above, this version ran against the version just before the feature and against Nacos 3.3.2 in three alternating rounds. The table shows the median. All three used the same PostgreSQL server with a pool limit of 40. Each was loaded through its own Java SDK by 32 threads that sent the same kind of request without pause, measured after a warm-up. Orbit used a service account. Nacos had authentication enabled, used its administrator account, and had a 2 GB heap.

| Requests per second | Before | After | Nacos 3.3.2 |
| --- | ---: | ---: | ---: |
| Read configuration, 1 KB | 5631 | 10009 | 11968 |
| Query service, 10 instances | 5726 | 9931 | 18080 |
| Publish configuration, different keys | 2050 | 2325 | 2663 |
| Register, then remove | 1723 | 1738 | 7237 |

The p50 of a configuration read fell from 5.5 to 2.9 milliseconds, and that of a service query from 5.3 to 3.0. During reads, the database used about 0.3 processor cores instead of 0.7 to 0.8. After the run, the Orbit process used about 160 MiB and Nacos about 2 GiB.

- **Account checks add cost.** Orbit checks a service account in the database on every request, so a revoked account stops working at once. Nacos caches authorization data, and changes can take 15 seconds to apply. With the administrator token, which Orbit checks without the database, one extra round reached 17521 configuration reads and 14816 service queries per second.
- **The Java SDK also limited the read results.** It used twice as much processor time as the Orbit node. For results after it was improved, see [fewer write round trips](#fewer-write-round-trips).
- **Registration did not get faster and remains much slower.** Nacos keeps ephemeral instances in memory only, while Orbit writes registrations to the database.
- **The difference in releases is normal variation.** The feature does not change releases. An extra round reached 2459 per second before and 2277 after.
- **Only requests that accept content up to 1 second old get faster.** New SDKs say so automatically. Older SDKs and programs that call the API directly perform about as before. In one extra round with an older SDK, configuration reads went from 6511 to 6138 and service queries from 6398 to 6328.
- **Changes from another node can take up to 1 second to appear.** On the four databases, the longest delay before another node returned the new content was 145 to 428 milliseconds.

To check correctness, three nodes handled random reads and writes for 45 to 50 seconds on each of the four databases while nodes repeatedly crashed and paused. About 130,000 requests that accept recent content and 32,000 that require current content were checked. None of the former returned content more than 1 second out of date, and none of the latter returned an old version.

### Fewer write round trips

Three more changes were made on top of reads served from node memory. For the rules, see the [architecture guide](architecture.en.md#transactions-locks-and-health).

- The instances or configurations to change are read together with taking the write lock, except on SQLite. On PostgreSQL, the last writes and the commit are also sent together.
- PostgreSQL reads the newest version of each key on its own. After repeated releases, it no longer scans old rows that are dead but not yet cleaned up.
- The Java SDK sends and receives on the network thread instead of switching threads several times per request. Nodes that use HTTPS are not affected.

On 2027-01-02, the versions before and after these changes and Nacos 3.3.2 ran in three alternating rounds under the same conditions as the [previous section](#reads-served-from-node-memory). The table shows the median in requests per second. Each Orbit version used its own Java SDK.

| Operation | Threads | Before | After | Nacos 3.3.2 |
| --- | ---: | ---: | ---: | ---: |
| Read configuration, 1 KB | 32 | 10675 | 15419 | 11131 |
| Query service, 10 instances | 32 | 9677 | 13474 | 18111 |
| Publish configuration, different keys | 32 | 2097 | 3196 | 2674 |
| Register, then remove | 32 | 1583 | 2256 | 8238 |
| Read configuration, 1 KB | 128 | 15761 | 23602 | 14092 |
| Query service, 10 instances | 128 | 13549 | 18865 | 23331 |
| Publish configuration, different keys | 128 | 3897 | 5133 | 2969 |
| Register, then remove | 128 | 2309 | 2897 | 10973 |

With 32 threads, the p50 of a configuration read fell from 2.7 to 1.9 milliseconds, that of a release from 14.7 to 9.8, and that of a registration from 19.3 to 13.9. After the run, the Orbit process used 164 to 216 MiB and Nacos about 2 GiB. Every request succeeded.

- **Reads are faster because of the Java SDK.** Reads on the server did not change. Other SDKs and programs that call the API directly read at the same speed as before.
- **Service queries remain below Nacos, and registration remains much slower.** Nacos keeps ephemeral instances in memory only, while Orbit writes registrations to the database.
- **The maximum heartbeat rate rose by about 12%.** With 3000 instances on PostgreSQL, the average of two alternating rounds went from 7877 to 8823 per second.
- **Writes improved mainly on PostgreSQL.** Two to four alternating rounds with the administrator token showed SQL Server releases going from an average of 602 to 671 per second and registrations from 573 to 719. The differences on MySQL and SQLite are within normal variation.
- **The gain is larger when the database is far from the node.** See [distance between nodes and the database](#distance-between-nodes-and-the-database).

Correctness was checked again with the method from the [previous section](#reads-served-from-node-memory). On the four databases, about 247,000 requests served from memory and 55,000 that require current content were checked. None returned old content.

### Pattern subscriptions

200 clients each used `service-*` to subscribe to all 200 services of one group, with 2000 instances in total on PostgreSQL. The rolling deployment produced 40000 notifications and none was missed. The p50, p95, and p99 were 50, 71, and 79 milliseconds, and the node used about 0.6 cores in steady operation. The `--all` option repeats this test.

### Incremental updates for large services

This section and the following ones, up to [Index use for fixed-length keys](#index-use-for-fixed-length-keys), compare results before and after each optimization. They were measured when the change was made, not in the same run as the table above, so the numbers differ slightly.

Previously, every change to an instance made the server build and send a complete list for each subscriber of the service, with one account query each. Now subscribers with the same filters share the payload, the SDK receives only [the instances that changed](streams.en.md#receive-only-the-instances-that-changed), and connections that push at the same time share one account query. The table shows results from the same machine. All 1000 instances and 1000 subscribers belong to one service, and 20 instances are replaced within 15 seconds.

| Measurement | Before | Incremental | Still receiving complete lists |
| --- | ---: | ---: | ---: |
| Data sent | 2945 MiB | 10 MiB | 1977 MiB |
| Rolling deployment notification | 5165 / 7217 / 7516 | 72 / 94 / 98 | 2269 / 3742 / 4848 |
| Heartbeat during the rolling deployment | 2887 / 5814 / 6318 | 4 / 10 / 19 | 9 / 1309 / 1517 |
| p95 to open all subscriptions | 4550 | 1669 | 1757 |
| Peak memory | 1209 MiB | 281 MiB | 327 MiB |

With 300 instances and 300 subscribers, notifications dropped from 234 / 395 / 458 to 35 / 60 / 63 milliseconds.

### Mass reconnects to a large service

When a node restarts, all of its subscribers disconnect at once, then reconnect together, and each one fetches the complete list. Previously, every new connection was sent its own uncompressed list, was registered separately, and needed one more account query. This used up the database connections, and heartbeats had to wait. Version 0.0.5 makes three changes.

- Lists are compressed with gzip. Identical lists are compressed once and shared by all connections.
- Subscriptions that arrive together are [registered in batches](../src/Orbit.Application/Streaming/Subscriptions.cs), and the account checks before a push share one query.
- After a disconnect, an SDK waits a random time between 0.1 and 2 seconds. Previously all clients returned between 0.25 and 0.33 seconds.

The table compares results before and after the change on one 4-core machine, shared by the load generator, one node, and the database. All subscriptions are dropped at once. Times count from the drop, so the results after the change include the random wait.

| Scenario | Metric | Before | After |
| --- | --- | ---: | ---: |
| PostgreSQL, 1 service, 3000 instances and 3000 subscribers | Data sent | 2973 MiB | 442 MiB |
| | All lists received | 10.9 s | 2.3 s |
| | Heartbeats meanwhile | 2405 / 4000 / 4223 | 74 / 130 / 150 |
| MySQL, 1 service, 3000 instances and 3000 subscribers | All lists received | 14.8 s | 3.1 s |
| | Heartbeats meanwhile | 2526 / 5045 / 5380 | 166 / 391 / 441 |
| SQLite, 500 services, 5000 instances and 5000 subscribers | All lists received | 4.2 s | 2.8 s |
| | Heartbeats meanwhile | 2109 / 2884 / 2934 | 132 / 248 / 270 |
| SQL Server, 1 service, 3000 instances and 3000 subscribers | Data sent | 2973 MiB | 442 MiB |
| | All lists received | 22.9 s | 6.7 s |
| | Heartbeats meanwhile | 4069 / 5255 / 5829 | 846 / 1119 / 1180 |
| SQL Server, 300 services, 3000 instances and 3000 subscribers | All lists received | Not measured | 7.8 s |
| | Heartbeats meanwhile | Not measured | 809 / 1380 / 1463 |

SQL Server recovers most slowly. Most of the time goes to registering subscriptions one after another within a namespace. No run had failed requests or wrong instance states. The load generator is a single thread and used about 0.8 cores itself when it received uncompressed content, so part of the time before the change comes from the generator. It decompresses a sample of the complete lists to check them. The four other-language SDKs have their own [acceptance tests](../tests/sdks.py).

### Large data sets

On 2026-12-31, the same 4-core machine was tested with 600,000 configuration versions (20,000 configurations with 30 versions each, about 2 KB per version), 100,000 release requests, and 500,000 audit records. The database and system caches were emptied before every start. Configurations, history, accounts, canaries, and requests were compared item by item before and after the upgrade, with no differences.

| Item | SQLite | PostgreSQL | MySQL | SQL Server |
| --- | ---: | ---: | ---: | ---: |
| Start 0.0.4, seconds | 2.6 | 1.4 | 18.1 | 11.4 |
| Upgrade to 0.0.5, seconds | 1.6 | 1.3 | 4.6 | 2.0 |
| Every later start, seconds | 1.7 | 1.2 | 3.2 | 2.0 |
| Read, history, and release, ms | 7–10 | 8–14 | 11–21 | 11–30 |
| First and last page of the configuration list, ms | 9 and 10 | 11 and 19 | 25 and 85 | 22 and 73 |
| Search by content, ms | 22 | 21 | 53 | 87 |
| Node memory, MiB | 125 | 229 | 195 | 182 |

- **Startup no longer checks every version.** Version 0.0.4 read all content on every start to confirm its encryption state. With MySQL, this once took longer than the 15-second limit, and the node did not start. Version 0.0.5 checks only when you first enable encryption or change the key.
- **Encrypting for the first time takes minutes.** Encrypting all 700,000 pieces of content took 340 seconds on PostgreSQL and 310 seconds on MySQL, and the node did not listen on its port meanwhile. Changing the key takes about as long, 353 seconds on PostgreSQL. Later starts are back to 1.2 seconds.

The same data was used to test the [off-site standby](recovery.en.md). The backup file was 1,479 MiB, and the process used no more than 130 MiB of memory while exporting or importing. Times are in seconds.

| Step | PostgreSQL | MySQL | SQL Server |
| --- | ---: | ---: | ---: |
| Export the backup | 18 | 23 | 31 |
| First import into an empty database | 61 | 78 | 180 |
| Replace it with a newer backup | 66 | 110 | 164 |
| Promote to primary | 1 | 4 | 7 |

Version 0.0.4 wrote row by row, and the first import took about 328 seconds on both PostgreSQL and MySQL, longer than the 5 minutes that promotion allows by default. One statement now writes several rows. When a backup is replaced, PostgreSQL and SQL Server empty whole tables instead of deleting row by row. The import is still one transaction, so a damaged file or a lost connection leaves the previous data in place. SQL Server is slower because it transfers content as UTF-16, which doubles the size of English text. With even more data, [raise the age limit](settings.en.md).

### Queued SQLite writes

Previously, when the SQLite write lock was busy, the driver held a thread and retried every 150 milliseconds. More concurrent writes meant more waiting threads, which also slowed down reads and heartbeats. Now writes in the same process [wait in an asynchronous queue](architecture.en.md#transactions-locks-and-health), and the next one starts as soon as the previous one finishes. The table shows results before and after the change on the same machine.

| Scenario | Before | After |
| --- | ---: | ---: |
| 1000 instances, steady heartbeat | 2 / 153 / 355 | 2 / 4 / 9 |
| 1000 instances, rolling deployment notification | 55 / 181 / 361 | 61 / 77 / 98 |
| 1000 instances, maximum heartbeats per second | 789 | 1717 |
| 5000 instances, p95 to open all subscriptions | 17533 | 3917 |
| 5000 instances, heartbeat during the rolling deployment | 29273 / 34008 / 36168 | 9 / 70 / 123 |
| 5000 instances, rolling deployment notification | 8148 / 11877 / 13414 | 83 / 141 / 191 |
| 5000 instances, false unhealthy marks | 40 | 0 |

### Deadlocks between cleanup and heartbeats

Previously on MySQL, the removal of expired instances and a heartbeat at the same moment occasionally waited for each other. MySQL rolled one of them back, and the heartbeat returned 503. This happened even when no instance had expired, because the cleanup also locked the live instance with the oldest heartbeat. It occurred 4 times in one run with 5000 instances. Now both [take locks in the same order](architecture.en.md#transactions-locks-and-health).

In the stress test, 5 nodes each ran the cleanup every 300 milliseconds, 20 times as often as by default, while 48 instances sent heartbeats continuously. Before the change, up to 7 deadlocks occurred within 5 seconds. After it, all 8654 heartbeats in 40 seconds succeeded without a deadlock.

### Interrupted writes while a node starts

Every starting node used to run its index creation statements again. Even when an index already exists, PostgreSQL first locks the whole table. Writes on the other nodes paused and occasionally failed with 503 because of a deadlock. This could happen during rolling upgrades and when adding nodes. A starting node now looks up each index first and creates it only if it is missing. MySQL and SQL Server were not affected.

The table compares both versions on the same machine. Eight threads kept publishing configurations and submitting releases while a second node started eight times.

| Metric | Before | After |
| --- | ---: | ---: |
| Failed writes | 4 | 0 |
| Slowest write during startup | 1.16 s | 0.17 s |

### Concurrent writes in several namespaces on SQL Server

On SQL Server, configurations published in several namespaces at the same time used to wait for each other, and most requests returned 503 because of deadlocks. Writes within one namespace already ran one after another and were not affected. There were two causes. While a table is small, SQL Server scans it instead of using the index, so a write waited for uncommitted rows from other namespaces. The range locks taken when saving instances also covered neighboring keys. Writes now [lock only the rows they need](architecture.en.md#transactions-locks-and-health). PostgreSQL and MySQL were not affected.

The table shows results from the same machine. Sixteen threads in 8 namespaces across two clusters published, submitted and approved releases, imported, and deleted configurations for 20 seconds.

| Metric | Before | After |
| --- | ---: | ---: |
| Successful requests | 35 | 7897 |
| Requests that returned 503 | 76 | 0 |
| Slowest request | 15.15 s | 0.37 s |

### Index use for fixed-length keys

PostgreSQL previously looked up instances, configurations, tokens, and subscription leases without the primary key index. It scanned the whole table instead, which became slower as data grew. When a `CHAR(64)` column is compared with a text parameter, PostgreSQL converts the column first. Orbit now converts the parameter. The table compares results on the same machine before and after the fix, with the default connection pool and 300 connections allowed in PostgreSQL.

| Case | Before | After |
| --- | ---: | ---: |
| 5000 instances, steady heartbeat | 34 / 735 / 856 | 4 / 10 / 56 |
| 5000 instances, rolling deployment notification | 3220 / 4238 / 4515 | 82 / 128 / 180 |
| 5000 instances, maximum heartbeats per second | 1022 | 2497 |
| 20,000 historical revisions, p50 to read one configuration | 3.46 | 2.44 |
| 20,000 historical revisions, p50 to publish one configuration | 17.80 | 10.50 |

MySQL and SQL Server use these indexes and are not affected.

## Power loss and network partitions

On 2026-12-30, separate network namespaces on one 4-core Linux machine stood in for several servers in three datacenters. A power loss dropped every packet to and from the server and killed its processes, so nothing answered.

- **Datacenter 1.** One database, one Orbit node, two backend instances, and one caller.
- **Datacenter 2.** One database, one Orbit node, one backend instance, and one caller.
- **Datacenter 3.** One etcd member only.

The database was a PostgreSQL 16 primary with a standby, set up as described in [Fail over the database automatically](operations.en.md#fail-over-the-database-automatically). Every second, each caller made 20 calls through `HttpClient` and 20 through YARP, with an 8-second timeout. Each of the two Orbit nodes kept releasing its own configuration.

| Failure | Service calls | Releases interrupted | Recovery |
| --- | --- | --- | --- |
| The primary database server loses power | All 7850 succeeded | About 23 seconds | The standby became the primary. No acknowledged release was lost |
| Datacenter 1 is cut off for 60 seconds | 15 of 8204 failed | About 23 seconds in datacenter 2. Until the network returned in datacenter 1 | The old primary stopped accepting writes, so there were never two primaries. Every application had the latest configuration after the network returned |
| An Orbit server loses power | All succeeded | The other node was not affected | Applications connected to it received new configuration from the other node after about 11 seconds |
| A backend server loses power | 7 failed | Not affected | Removed from the instance list after about 12 seconds |

- The failed calls used connections opened before the failure. They got no response and waited until the caller timed out. New connections wait at most 3 seconds, so they did not cause failures.
- Right after a failure, some calls waited 3 seconds before moving to another instance. During the partition a call could meet two unreachable instances in a row and wait up to 6 seconds.
- While datacenter 1 was cut off, its applications could still call each other but could not release configuration or register instances.

All servers shared one physical machine. The times depend mainly on timeout settings and do not represent the latency or throughput of real datacenters.

### MySQL and SQL Server failover

On 2026-12-31, containers on the same 4-core machine ran a primary with its replicas. Two Orbit nodes formed one cluster. Eight configurations were released and read continuously, with 30 instances and 17 subscriptions kept alive. For a power loss, the database was cut off from the network and its processes were killed. For an unresponsive primary, the whole database was frozen and then resumed after the failover.

- **MySQL 8.4.13.** Three servers in an InnoDB Cluster with the XCOM communication stack, reached through MySQL Router 8.4.13. The cluster elected its own primary.
- **SQL Server 2022.** Two synchronous-commit replicas, reached through HAProxy. A test script promoted the replica 6 seconds after the failure.

The results of these two setups come first, followed by SQL Server with automatic failover through Pacemaker.

| Failure | Releases interrupted with MySQL | Releases interrupted with SQL Server |
| --- | --- | --- |
| The primary loses power | 21.7 seconds | 7.6 seconds |
| The primary stops responding and comes back later | 36.5 seconds | 8.1 seconds |
| Planned change of primary | 15.1, 0.1, and 0.4 seconds in three runs | 3.1 and 1.1 seconds in two runs |

- The two databases acknowledged 3,436 and 3,654 releases. None were lost, and the versions of every configuration were in order.
- Reads did not fail during the interruptions, because the nodes answered from memory. All 30 instances stayed in the list, and no subscription received older content.
- The old primary rejoined as a replica after it came back.

The SQL Server times include the 6 seconds the script waited. Real times depend on your cluster manager.

A further test used Pacemaker 2.1 and Corosync for automatic failover. Two database servers used synchronous commit, and a third stored only the configuration and voted. Applications reached the current primary through a virtual IP. When the primary stopped responding, the cluster forced it off before promoting the replica.

| Failure | Releases interrupted |
| --- | --- |
| The primary loses power | 11.6 seconds |
| The primary stops responding and restarts later | 11.3 seconds |
| The database process crashes | 6.8 seconds, recovered by a restart on the same server |
| Planned change of primary | 2.7 and 2.1 seconds in two runs |

In total, 6,927 releases were acknowledged. None were lost, the versions of every configuration were in order, no read failed, and no subscription received older content. The resource script was written for this test and uses only the public failover commands of SQL Server. `mssql-server-ha` from Microsoft was not tested, and its failover times may differ.

### Distance between nodes and the database

One Orbit node connected to PostgreSQL through a proxy with a fixed delay. The 100 instances belonged to 10 services. Latencies are in milliseconds and list p50, p95, and p99.

The test on 2027-01-02 compared 0.0.6 with the two changes in 0.0.7 that [reduce round trips](architecture.en.md#transactions-locks-and-health). No request failed. The released 0.0.7 contains both changes. For the second change, see [fewer write round trips](#fewer-write-round-trips).

| Measured round trip | Version | Registrations per second | Steady heartbeat | Rolling deployment notification | Maximum heartbeats per second |
| ---: | --- | ---: | ---: | ---: | ---: |
| 3 | 0.0.6 | 332 | 24 / 37 / 42 | 82 / 85 / 85 | 1831 |
| 3 | First change | 393 | 20 / 29 / 31 | 81 / 95 / 95 | 2245 |
| 3 | Second change | 364 | 13 / 17 / 19 | 31 / 58 / 58 | 3184 |
| 7 | 0.0.6 | 259 | 58 / 85 / 89 | 151 / 212 / 212 | 794 |
| 7 | First change | 303 | 44 / 68 / 72 | 129 / 133 / 133 | 960 |
| 7 | Second change | 360 | 25 / 39 / 41 | 72 / 76 / 76 | 1330 |
| 31 | 0.0.6 | 113 | 294 / 364 / 373 | 624 / 643 / 643 | 205 |
| 31 | First change | 179 | 232 / 299 / 315 | 523 / 532 / 532 | 256 |
| 31 | Second change | 222 | 131 / 171 / 192 | 293 / 302 / 303 | 377 |

Requests were also sent one at a time over a connection with a 50-millisecond round trip. From 0.0.6 through the first and second changes, publishing a configuration took 742, 267, and 164 milliseconds, a registration 474, 212, and 108, and a heartbeat 264, 211, and 106. Reading a configuration and querying a service still take 3 round trips, about 160 milliseconds.

## Long runs with injected faults

On 2026-12-30, [soak.py](../tests/soak.py) ran for 20 minutes against each of the four databases, and all four runs passed. They ran at the same time on one 4-core Linux machine and shared its CPU. Use these numbers to judge stability, not to compare database throughput.

- Two nodes. Each of 8 configuration keys had one writer, one reader, and two watchers. Three clients renewed 30 ephemeral instances. Instances became unhealthy after 5 seconds and expired after 8 seconds.
- The test took turns killing one node, disconnecting the database for 10 seconds, and making the database hang for 10 seconds, with 4 seconds of normal operation after each recovery. SQLite had node failures only.
- Throughout the run, the test checked that configuration never went back, no confirmed write was lost, watchers received the latest value, and no instance was wrongly removed.

| Database | Faults | Reads | Reads from the in-memory copy | Writes | Median notification delay | Longest notification delay | Peak memory, first and last 10 minutes |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| SQLite | 135 | 166,423 | 0 | 75,128 | 48 ms | 1.8 s | 152, 141 MB |
| PostgreSQL | 91 | 122,798 | 56,708 | 16,625 | 245 ms | 12.3 s | 207, 203 MB |
| MySQL | 89 | 111,030 | 58,348 | 14,933 | 339 ms | 11.8 s | 211, 217 MB |
| SQL Server | 88 | 112,238 | 48,278 | 11,567 | 401 ms | 12.0 s | 249, 220 MB |

The longest notification delay is roughly the 10-second outage plus recovery time. Writes fail during the outage, clients retry them after recovery, and watchers are then notified. Memory is from the node that was never restarted.

On 2027-01-02, the version with [merged reads and releases](#merged-reads-and-releases) repeated this test under the same conditions. All four databases passed.

| Database | Faults | Reads | From the in-memory copy | Writes | Median notification delay | Longest notification delay | Peak memory, first and last 10 minutes |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| SQLite | 154 | 178,308 | 0 | 83,514 | 42 ms | 0.7 seconds | 159, 150 MB |
| PostgreSQL | 96 | 137,102 | 69,520 | 35,847 | 69 ms | 10.4 seconds | 179, 182 MB |
| MySQL | 97 | 117,067 | 69,213 | 14,077 | 337 ms | 11.2 seconds | 190, 195 MB |
| SQL Server | 96 | 131,209 | 66,873 | 33,360 | 103 ms | 10.8 seconds | 231, 239 MB |

On the same day, a complete call chain checked the application traffic during failures: one YARP gateway, two processes each of an order, an inventory, and a payment service, and two Orbit nodes. While orders kept arriving, one node was killed first and then the database. All 1902 orders on PostgreSQL 17, MySQL 8.4, and SQL Server 2022 succeeded. After the database restarted, the nodes were ready again within 5 seconds.

On 2026-12-31, version 0.0.5 ran for 3 hours against MySQL 8.4 and for 3 hours against SQL Server 2022. Both runs passed. They ran on one 4-core cloud machine at the same time as the [business simulation](#three-hour-business-simulation) below.

| Database | Faults | Reads | Reads from the in-memory copy | Writes | Median notification delay | Longest notification delay | Peak memory, first and second half |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| MySQL | 867 | 1,069,996 | 625,308 | 166,338 | 216 ms | 11.9 s | 212, 215 MB |
| SQL Server | 865 | 1,199,258 | 593,607 | 200,732 | 122 ms | 11.8 s | 236, 241 MB |

The node that was never restarted was also sampled every 30 seconds for 2 hours and 40 minutes. Average memory barely changed from one half hour to the next. Open files, connections, and threads did not grow.

| Database | Average memory in each half hour | Open files and connections | Threads |
| --- | --- | --- | --- |
| MySQL | 190, 191, 190, 190, 192, 191 MiB | 322 to 327 | 27 to 28 |
| SQL Server | 205, 204, 204, 207, 206, 206 MiB | 332 to 337 | 30 to 32 |

## Long run

### Three-hour business simulation

On 2026-12-31, a complete call chain ran on version 0.0.5 for 3 hours on a 4-core cloud machine. A script generated the requests. They were not real user traffic.

- A YARP gateway forwarded requests to 3 order services using the .NET SDK. The order services called 2 stock services using the Python SDK. Every address came from Orbit.
- Two Orbit nodes shared one PostgreSQL 17 database. A configuration was released every 5 seconds, and the test checked that every order service read the new value.
- A fault was injected every 20 to 30 seconds, 469 in total.

Of 2.57 million requests, 63 failed, about 25 per million.

| Fault | Times | Requests during the fault | Failed |
| --- | ---: | ---: | ---: |
| Rolling restart of an order service | 118 | 248,292 | 0 |
| Restart of a stock service | 59 | 143,275 | 0 |
| Normal restart of an Orbit node | 59 | 142,016 | 0 |
| Orbit node killed | 58 | 249,138 | 0 |
| Database restart | 58 | 122,681 | 0 |
| Order service killed | 59 | 165,458 | 48 |
| Stock service killed | 58 | 154,190 | 15 |

Every failure happened while a business process was being killed, which cut off the requests it was handling. Callers can retry requests that are safe to repeat. Restarting Orbit or the database did not affect business requests.

The time from a release to an order service reading the new value was 0.06 seconds at p50, 0.7 seconds at p99, and 5.3 seconds at most. Of 2080 releases, 3 met a database restart and did not complete. The script did not retry them.

The gateway was never restarted. Its average memory in each half hour was 112, 125, 120, 120, 119, and 120 MiB.

### 100 minutes at high request rates

On 2026-12-30, two Orbit nodes sharing one PostgreSQL 16 database ran for 100 minutes on one 4-core Linux machine. High request rates packed many operations into a short time.

- 300 instances sent a heartbeat every second, 5 times the default rate. Each instance was replaced after 1 to 4 minutes.
- Three tasks kept releasing, reading, and deleting configuration. Every release was read back and compared at once.
- 120 subscriptions disconnected and reconnected every 20 to 90 seconds.
- Three applications using the SDK ran alongside. One of them kept calling the other two through `HttpClient` and YARP.

All 1.94 million operations and 240,000 service calls succeeded, and no read returned old configuration. The 1.8 million heartbeats equal about two days for 50 instances at the default rate.

| Measurement | Minutes 5 to 20 | Last 20 minutes |
| --- | ---: | ---: |
| Average memory of the two nodes | 163 / 180 MiB | 166 / 191 MiB |
| Average memory of the three applications | 131 / 133 / 143 MiB | 125 / 127 / 138 MiB |
| Open files and connections per node | 509 / 504 | 500 / 493 |
| Average database connections | 30 | 20 |
| Heartbeat p50 | 3.4 milliseconds | 3.4 milliseconds |

In the last 40 minutes, the first node's memory did not grow, and the second grew by about 2 MiB per hour. The later [3-hour runs with injected faults](#long-runs-with-injected-faults) showed no steady growth. Runs lasting several days have not been tested, so keep watching `orbit_memory_bytes` in production.

The database grew by about 9 MiB per hour, which matches the number of new audit records. Audit records are kept for 30 days, so reserve space if you make frequent changes.
