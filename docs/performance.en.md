# Local performance baseline

[简体中文](performance.md) · **English**

[Small benchmark](../tests/load.py) · [Fleet benchmark](../tests/fleet_load.py) · [Testing guide](testing.en.md) · [Monitoring and operations](operations.en.md)

## Repeat the benchmark

Run these commands from the repository root with the .NET 10 SDK and Python 3.10 or later. The script starts a real Release server on a random loopback port with a dedicated temporary SQLite file, then cleans up on exit. It accepts no server address, ignores external test database settings, and prints JSON to the terminal.

```sh
dotnet restore Orbit.slnx --locked-mode -m:1
dotnet build Orbit.slnx -c Release --no-restore -m:1
python3 -B tests/load.py --instances 80 --watchers 20 --rounds 5
```

## Measurements on 2026-12-30

The test ran development build 0.4.0 of Orbit in a shared Linux x86_64 environment using Python 3.12.16. The client and server shared one host. Samples exclude registration, initial discovery, initial configuration, and one warm-up watch. The **10.839-second** measurement window includes synchronization between rounds and metrics collection.

- One namespace, one service, four availability zones, and 80 persistent instances. Every discovery request checked the number of instances returned.
- Each round started 20 long polls, two readers, and one writer concurrently. Each reader alternated between 10 discovery requests and 10 configuration reads. The writer updated another configuration key 20 times in succession.
- In each round, the test started the watch threads, waited 500 milliseconds, sampled metrics once, and submitted a revision-checked update. The 5 rounds produced 100 matching change notifications. The change in the server error count was 0.

### Client latency

All figures are in milliseconds. The test used a monotonic clock, sorted samples by duration, and rounded percentile ranks up to the next whole position. Client timing includes Python request construction, local connection setup, HTTP transmission and reception, and JSON parsing.

| Operation | Samples | p50 | p95 | p99 |
| --- | ---: | ---: | ---: | ---: |
| Discover 80 instances | 100 | 97.780 | 251.975 | 281.107 |
| Read configuration | 100 | 48.560 | 149.120 | 195.551 |
| Publish configuration | 105 | 72.233 | 224.741 | 368.166 |
| Start of long poll to notification | 100 | 1035.061 | 1374.446 | 1404.785 |
| Start of publication to notification at each watcher | 100 | 406.917 | 773.095 | 802.923 |

The last two rows measure the same notifications. Total long-poll time includes the deliberate wait before publishing. Notification latency starts when the client submits the write and includes the write itself.

### Process and storage

At `/metrics`, the `orbit_memory_bytes` gauge reports the server process working set. It measured **103.55 MiB** after warm-up. The sample maximum and final measurement were both **123.34 MiB**. Sampling occurred once before publishing in each round and once after all tasks completed. Brief memory peaks between samples may have gone unobserved.

The table below uses the difference between cumulative Prometheus histograms before and after the run. Times are in milliseconds. The mean divides cumulative duration by count. The percentile columns show only the upper bound of the corresponding bucket.

| Metric | Count | Mean | p50 upper bound | p95 upper bound | p99 upper bound |
| --- | ---: | ---: | ---: | ---: | ---: |
| `orbit_connection_seconds` | 634 | 0.24138 | 1 | 1 | 25 |
| `orbit_database_seconds` | 634 | 13.41105 | 5 | 50 | 250 |
| `orbit_watch_seconds` | 100 | 912.87277 | 1000 | 5000 | 5000 |

Connection timing covers the driver's `OpenAsync`, including any time waiting for the pool and opening the connection. Current instrumentation cannot isolate pool wait time. Database samples include server background tasks and repeated watch queries. These results describe only this local SQLite workload. They cannot predict PostgreSQL, MySQL, multi-node performance, or peak production capacity.

## Benchmark with thousands of instances

In [`tests/fleet_load.py`](../tests/fleet_load.py), every simulated instance uses its own connection and sends a heartbeat every 5 seconds. Every subscriber watches one service over SSE. The script measures registration, subscription setup, steady operation, a rolling deployment, and the maximum heartbeat rate. The rolling deployment replaces a share of the instances within 15 seconds and records how long each subscriber takes to see the new ones. The script starts only local processes and requires Linux.

```sh
python3 -B tests/fleet_load.py --instances 1000 --services 100 --subscribers 1000
```

It uses a temporary SQLite database by default. For an external database, set `ORBIT_TEST_PROVIDER` and `ORBIT_TEST_CONNECTION_STRING`, and point them only to a dedicated empty database. `--nodes 2` starts two nodes. `--crash 10` stops heartbeats for a tenth of the instances and checks the cleanup. Subscribers receive only the instances that changed, as the SDK does. Add `--full` to receive the complete list every time.

### Results on 2026-12-30

The test ran Orbit 0.5.1 with Python 3.13, PostgreSQL 16, and MySQL 8.0. The load generator, one Orbit node, and the database shared one 4-core Linux machine, so separate machines should do better. The PostgreSQL connection pool was limited to 40. Every service had 10 instances, except in the two rows where all instances belong to one service. The rolling deployment replaced 10% of the instances unless noted. Latencies are in milliseconds and list p50, p95, and p99.

| Database | Instances / services / subscribers | Registrations per second | Steady heartbeat | Rolling deployment notification | Maximum heartbeats per second | Peak memory |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| PostgreSQL | 1000 / 100 / 1000 | 230 | 4 / 6 / 13 | 59 / 63 / 73 | 2250 | 262 MiB |
| PostgreSQL | 5000 / 500 / 5000 | 301 | 4 / 10 / 46 | 80 / 139 / 214 | 2388 | 635 MiB |
| PostgreSQL | 1000 / 1 / 1000 | 214 | 5 / 7 / 8 | 74 / 92 / 108 | 2668 | 290 MiB |
| PostgreSQL, 2% replaced | 3000 / 1 / 3000 | 259 | 4 / 7 / 42 | 131 / 161 / 207 | 2727 | 595 MiB |
| PostgreSQL | 10000 / 1000 / 9000 | 232 | 75 / 2039 / 2251 | 1411 / 2767 / 3148 | 1762 | 1011 MiB |
| MySQL | 1000 / 100 / 1000 | 205 | 5 / 7 / 11 | 62 / 74 / 105 | 1824 | 269 MiB |
| MySQL | 5000 / 500 / 5000 | 181 | 11 / 93 / 363 | 192 / 483 / 722 | 1794 | 603 MiB |
| SQLite | 1000 / 100 / 1000 | 681 | 2 / 4 / 9 | 61 / 77 / 98 | 1717 | 254 MiB |
| SQLite | 5000 / 500 / 5000 | 605 | 3 / 1019 / 1237 | 83 / 141 / 191 | 1994 | 652 MiB |

The results for 10000 instances predate incremental updates, when every change pushed the complete list. The MySQL run with 5000 instances almost fully used the processor and varied between runs. The p95 of its rolling deployment notifications ranged from 349 to 1369 milliseconds. The steady phase of the SQLite run with 5000 instances includes heartbeats that were delayed while the subscribers connected. In another run, leaving out the first 3 seconds of that phase gave 2 / 19 / 60 milliseconds.

No run had a failed request, dropped a subscription, missed a change, or marked a running instance as unhealthy. In a separate run, 10% of 1000 instances stopped sending heartbeats. After 34 seconds, discovery had removed only those instances.

- **Scale.** This machine still had headroom at 5000 instances. At 10000 the processor was almost fully used and the heartbeat p95 was about 2 seconds. That is well below the 15-second unhealthy threshold, and no instance was misjudged.
- **Two nodes.** With 5000 instances spread over two nodes, rolling deployment notifications took 81 / 222 / 321 milliseconds. Both nodes shared the same machine, so this run shows only that several nodes work, not how well they scale.

### Known limits

- **First list of a large service.** Every new connection receives the complete list once. When 3000 subscribers connected at the same time to a service with 3000 instances, the server sent 2.9 GiB. It took about 11 seconds to reach all of them, and the heartbeat p99 was about 5 seconds meanwhile. The same happens when many clients reconnect after a node restarts.
- **Clients without incremental updates.** If your own client does not pass `incremental=true`, every change to a large service still sends the complete list. See [Incremental updates for large services](#incremental-updates-for-large-services).
- **SQLite writes.** SQLite allows only one writer at a time, so registrations, heartbeats, configuration changes, and new subscriptions wait in line. When 5000 subscribers connected at the same time, heartbeats waited about 4 seconds and returned to normal once the backlog was cleared. Use an external database if you need several machines or failover.
- **Connections.** Each node's connection pool allows up to 100 connections by default, while PostgreSQL allows only 100 in total. When connections run out, requests return 503, and instances expire if that lasts too long. [Limit the pool](operations.en.md#set-the-database-connection-pool) when you run several nodes.

### Incremental updates for large services

Previously, every change to an instance made the server build and send a complete list for each subscriber of the service, with one account query each. Now subscribers with the same filters share the payload, the SDK receives only [the instances that changed](streams.en.md#receive-only-the-instances-that-changed), and connections that push at the same time share one account query. The table shows results from the same machine. All 1000 instances and 1000 subscribers belong to one service, and 20 instances are replaced within 15 seconds.

| Measurement | Before | Incremental | Still receiving complete lists |
| --- | ---: | ---: | ---: |
| Data sent | 2945 MiB | 10 MiB | 1977 MiB |
| Rolling deployment notification | 5165 / 7217 / 7516 | 72 / 94 / 98 | 2269 / 3742 / 4848 |
| Heartbeat during the rolling deployment | 2887 / 5814 / 6318 | 4 / 10 / 19 | 9 / 1309 / 1517 |
| p95 to open all subscriptions | 4550 | 1669 | 1757 |
| Peak memory | 1209 MiB | 281 MiB | 327 MiB |

With 300 instances and 300 subscribers, notifications dropped from 234 / 395 / 458 to 35 / 60 / 63 milliseconds.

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

### Index use for fixed-length keys

PostgreSQL previously looked up instances, configurations, tokens, and subscription leases without the primary key index. It scanned the whole table instead, which became slower as data grew. When a `CHAR(64)` column is compared with a text parameter, PostgreSQL converts the column first. Orbit now converts the parameter. The table compares results on the same machine before and after the fix, with the default connection pool and 300 connections allowed in PostgreSQL.

| Case | Before | After |
| --- | ---: | ---: |
| 5000 instances, steady heartbeat | 34 / 735 / 856 | 4 / 10 / 56 |
| 5000 instances, rolling deployment notification | 3220 / 4238 / 4515 | 82 / 128 / 180 |
| 5000 instances, maximum heartbeats per second | 1022 | 2497 |
| 20,000 historical revisions, p50 to read one configuration | 3.46 | 2.44 |
| 20,000 historical revisions, p50 to publish one configuration | 17.80 | 10.50 |

MySQL uses these indexes and is not affected. SQL Server was not benchmarked.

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

## Legacy SQLite migration sample

After building Release, run `python3 tests/migration_load.py`. The script populates a temporary directory with 1,000 application keys, 20 versions per key, 1,024 ASCII bytes of content per version, and a small set of legacy compatibility data. It uses a real server to import the data and query the new tables, checking total history and current active rows.

| Measurement | Result |
| --- | ---: |
| Generated historical revisions | 20,000 |
| Current versions after import | 1,000 |
| Process start to cluster join | 43.337 seconds |
| Peak resident memory of the Linux process | 95,276 KiB |
| Total SQLite-related file size at verification | 116,001,456 bytes |

Timing includes process initialization and table creation and excludes test data generation. Memory is the process `VmHWM` reported by Linux when sampled. Disk size includes retained legacy tables and journal files present at the time. Other builds and tests were running concurrently. Benchmark a real upgrade separately using your production data volume, individual content sizes, and disk performance.
