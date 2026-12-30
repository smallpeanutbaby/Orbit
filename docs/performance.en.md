# Local performance baseline

[简体中文](performance.md) · **English**

[Benchmark script](../tests/load.py) · [Testing guide](testing.en.md) · [Monitoring and operations](operations.en.md)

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
