"""千级实例压测。每个模拟实例使用独立连接，按服务端建议的间隔续约，并通过 SSE 订阅一个服务。

默认使用临时 SQLite。设置 ORBIT_TEST_PROVIDER 和 ORBIT_TEST_CONNECTION_STRING 可改用外部数据库，
请仅指向专用的空数据库。只启动并连接本机进程，不接受服务端地址。读取 /proc，仅支持 Linux。
"""

import argparse
import asyncio
from collections import Counter
import itertools
import json
import os
from pathlib import Path
import random
import resource
import tempfile
import time
from urllib.parse import urlencode, urlsplit
import zlib

from cluster import DLL, Node, RUN
from load import histogram, percentiles, require, scrape
from orbit_http import API, HEARTBEAT, INSTANCES, DISCOVERY


NAMESPACE = "fleet-" + RUN
TICKS = os.sysconf("SC_CLK_TCK")
# 压缩后的每个事件单独结束，以这四个字节结尾。
FLUSHED = b"\x00\x00\xff\xff"


class Connection:
    """一条长期复用的 HTTP/1.1 连接。服务端关闭空闲连接时重连一次。"""

    def __init__(self, base, token):
        address = urlsplit(base)
        self.host, self.port, self.token = address.hostname, address.port, token
        self.reader = self.writer = None
        self.busy = asyncio.Lock()

    def head(self, method, path, protocol, length=None, compressed=False):
        lines = [f"{method} {path} {protocol}", f"Host: {self.host}:{self.port}", f"Authorization: Bearer {self.token}"]
        if compressed:
            lines.append("Accept-Encoding: gzip")
        if length is not None:
            lines += ["Content-Type: application/json", f"Content-Length: {length}"]
        return ("\r\n".join(lines) + "\r\n\r\n").encode()

    async def open(self):
        self.reader, self.writer = await asyncio.open_connection(self.host, self.port, limit=2**26)

    async def call(self, method, path, values=None):
        """返回状态码和正文，由调用方统计失败。"""
        body = None if values is None else json.dumps(values).encode()
        message = self.head(method, path, "HTTP/1.1", None if body is None else len(body)) + (body or b"")
        # 更换实例时，上一次心跳可能还没有返回。
        async with self.busy:
            for attempt in range(2):
                try:
                    if self.writer is None:
                        await self.open()
                    self.writer.write(message)
                    return await self.receive()
                except (ConnectionError, asyncio.IncompleteReadError):
                    self.close()
                    if attempt:
                        return 0, b""

    async def receive(self):
        head = (await self.reader.readuntil(b"\r\n\r\n")).decode().split("\r\n")
        status = int(head[0].split()[1])
        fields = dict(line.lower().split(": ", 1) for line in head[1:] if ": " in line)
        if "content-length" in fields:
            return status, await self.reader.readexactly(int(fields["content-length"]))
        body = b""
        while fields.get("transfer-encoding") == "chunked":
            size = int(await self.reader.readuntil(b"\r\n"), 16)
            body += (await self.reader.readexactly(size + 2))[:-2]
            if size == 0:
                break
        return status, body

    def close(self):
        if self.writer is not None:
            self.writer.close()
        self.reader = self.writer = None


class Change:
    """一次实例更换。新实例的元数据带有唯一标记，订阅者收到含标记的列表时即完成。"""

    def __init__(self, marker, service, waiting):
        self.marker, self.service, self.waiting = marker.encode(), service, waiting
        self.started = time.perf_counter()


class Fleet:
    """一批实例及其订阅者，记录各阶段的耗时、失败次数和推送量。"""

    def __init__(self, nodes, token, args):
        self.nodes, self.token, self.args = nodes, token, args
        self.instances = [self.instance(i, 0) for i in range(args.instances)]
        self.links = [Connection(nodes[i % len(nodes)].base, token) for i in range(args.instances)]
        self.beat, self.notify, self.lag = [], [], []
        self.failures = Counter()
        self.changes = {}
        self.frames = self.received = self.false_alarms = self.disconnects = 0
        # 正在接收的订阅连接。集中断开时记录每个订阅者取回完整列表的时间。
        self.streams, self.dropped_at, self.rejoined = {}, None, []
        self.paused = set()
        # 已到计划时刻但尚未完成的心跳。
        self.pending = set()
        self.first_frames = []
        self.interval = 5.0

    def instance(self, index, generation):
        # 更换实例时换用新地址，与容器重建一致。
        return dict(namespaceId=NAMESPACE, group="load", service=f"service-{index % self.args.services:04}", zone="a",
                    ip=f"10.{generation}.{index // 250}.{index % 250 + 1}", port=8080)

    def metadata(self, index, generation):
        return {"version": "1.4.2", "owner": "fleet", "marker": f"m-{generation}-{index}-"}

    async def register(self, index, generation=0):
        started = time.perf_counter()
        while True:
            status, _ = await self.links[index].call(
                "POST", INSTANCES, dict(self.instances[index], metadata=self.metadata(index, generation)))
            if status == 201:
                return (time.perf_counter() - started) * 1000
            await self.retry("register", status)

    async def retry(self, action, status):
        """与 SDK 一样只重试临时故障，并随机错开时间。每次失败都计数，其他错误直接结束压测。"""
        self.failures[f"{action} {status}"] += 1
        require(status == 0 or status >= 500, f"{action} 返回 {status}")
        await asyncio.sleep(random.uniform(0.2, 0.5))

    async def heartbeat(self, index, stop):
        """按固定时刻表发送。耗时从计划时刻算起，服务端变慢时不会因为少发请求而低估延迟。"""
        due = time.perf_counter() + random.random() * self.interval
        while not stop.is_set():
            self.pending.add(due)
            await asyncio.sleep(max(0, due - time.perf_counter()))
            if index not in self.paused:
                status, _ = await self.links[index].call("POST", HEARTBEAT, self.instances[index])
                if index not in self.paused:
                    self.beat.append((due, (time.perf_counter() - due) * 1000))
                    if status != 200:
                        self.failures[f"heartbeat {status}"] += 1
            self.pending.discard(due)
            due += self.interval

    async def beats_between(self, first, last):
        """返回计划在此区间发送的心跳耗时。等它们全部完成，避免漏掉最慢的请求。"""
        while any(due < last for due in self.pending):
            await asyncio.sleep(0.02)
        return percentiles(elapsed for due, elapsed in self.beat if first <= due < last)

    async def subscribe(self, number, ready):
        """保持一条 SSE 订阅，断开后重连。收到首个实例列表时放行 ready，按模式订阅时等到全部服务。"""
        service = None if self.args.all else f"service-{number % self.args.services:04}"
        target = dict(pattern="service-*") if self.args.all else dict(service=service)
        link = Connection(self.nodes[(number + 1) % len(self.nodes)].base, self.token)
        query = urlencode(dict(namespaceId=NAMESPACE, group="load", appId="fleet", **target,
                               clientId=str(number), incremental=not self.args.full))
        # HTTP/1.0 响应不分块，可以直接按空行切分 SSE 帧。
        message = link.head("GET", f"{API}/services/stream?{query}", "HTTP/1.0", compressed=not self.args.plain)
        started, first = time.perf_counter(), True
        while True:
            status, opening = 0, True
            try:
                await link.open()
                link.writer.write(message)
                head = await link.reader.readuntil(b"\r\n\r\n")
                status, packed = int(head.split(b" ", 2)[1]), b"content-encoding: gzip" in head.lower()
                self.streams[number] = link
                if packed:
                    self.received += len(await link.reader.readexactly(10))
                while status == 200:
                    frame = await link.reader.readuntil(FLUSHED if packed else b"\n\n")
                    now = time.perf_counter()
                    self.received += len(frame)
                    if packed:
                        # 订阅者与服务端共用处理器。大列表只抽查一部分能否解压，避免测到压测端自身的耗时。
                        skip = service and opening and number % 50 and len(frame) > 4096 and not self.changes.get(service)
                        frame = b"event: service\n" if skip else zlib.decompress(frame + b"\x03\x00", -15)
                        require(skip or frame.endswith(b"\n\n"), "压缩后的事件不完整")
                    if not frame.startswith((b"event: service\n", b"event: service-changes\n", b"event: services\n")):
                        continue
                    if first and not service and b"event: services\n" not in frame:
                        continue
                    if first:
                        first = False
                        self.first_frames.append((now - started) * 1000)
                        ready.release()
                    elif opening and self.dropped_at:
                        self.rejoined.append((now - self.dropped_at) * 1000)
                    opening = False
                    self.accept(number, service, frame, now)
            except (ConnectionError, asyncio.IncompleteReadError):
                pass
            finally:
                self.streams.pop(number, None)
                link.close()
            if self.dropped_at and opening is False and len(self.rejoined) < self.args.subscribers:
                # 与 SDK 首次重连的等待时间一致。
                await asyncio.sleep(random.uniform(0.1, self.args.spread / 1000))
                continue
            if status == 200:
                self.disconnects += 1
                status = 0
            await self.retry("subscribe", status)

    def accept(self, number, service, frame, now):
        self.frames += 1
        for change in self.changes.get(service, []) if service else [item for items in self.changes.values() for item in items]:
            if number in change.waiting and change.marker in frame:
                change.waiting.discard(number)
                self.notify.append((now - change.started) * 1000)
        if not self.paused and b'"healthy":false' in frame:
            self.false_alarms += 1

    async def replace(self, index, generation):
        """注销旧实例并注册新实例，等待该服务的每个订阅者都看到新实例。"""
        self.paused.add(index)
        status, _ = await self.links[index].call("DELETE", INSTANCES + "?" + urlencode(self.instances[index]))
        if status != 204:
            self.failures[f"unregister {status}"] += 1
        self.instances[index] = self.instance(index, generation)
        service = self.instances[index]["service"]
        marker = self.metadata(index, generation)["marker"]
        watchers = range(self.args.subscribers) if self.args.all else \
            range(index % self.args.services, self.args.subscribers, self.args.services)
        change = Change(marker, service, set(watchers))
        self.changes.setdefault(service, []).append(change)
        await self.register(index, generation)
        self.paused.discard(index)
        return change

    async def reconnect(self):
        """同时断开全部订阅，等待每个订阅者重新取得完整列表。"""
        self.rejoined, self.dropped_at = [], time.perf_counter()
        for link in list(self.streams.values()):
            link.writer.close()
        async with asyncio.timeout(120):
            while len(self.rejoined) < self.args.subscribers:
                await asyncio.sleep(0.02)
        self.dropped_at = None

    async def watch_lag(self):
        """压测端自身过载会抬高所有耗时，记录事件循环的延迟以判断结果是否可信。"""
        while True:
            started = time.perf_counter()
            await asyncio.sleep(0.02)
            self.lag.append((time.perf_counter() - started - 0.02) * 1000)


class Usage:
    """一个阶段的处理器、数据库事务和推送量。数据库占用取整机与已知进程的差值。"""

    def __init__(self, fleet):
        self.fleet = fleet
        self.first = self.read()

    def read(self):
        fields = [int(v) for v in Path("/proc/stat").read_text().split("\n", 1)[0].split()[1:9]]
        servers = 0
        for node in self.fleet.nodes:
            stat = Path(f"/proc/{node.proc.pid}/stat").read_text().rsplit(")", 1)[1].split()
            servers += int(stat[11]) + int(stat[12])
        own = resource.getrusage(resource.RUSAGE_SELF)
        return dict(at=time.perf_counter(), busy=(sum(fields) - fields[3] - fields[4]) / TICKS, servers=servers / TICKS,
                    own=own.ru_utime + own.ru_stime, bytes=self.fleet.received, frames=self.fleet.frames,
                    metrics=[scrape(node) for node in self.fleet.nodes])

    def report(self):
        a, b = self.first, self.read()
        seconds = b["at"] - a["at"]
        cores = {key: (b[key] - a[key]) / seconds for key in ("servers", "own", "busy")}
        transactions = [histogram(x, y, "database") for x, y in zip(a["metrics"], b["metrics"])]
        return dict(
            seconds=round(seconds, 2), server_cores=round(cores["servers"], 2), client_cores=round(cores["own"], 2),
            other_cores=round(cores["busy"] - cores["servers"] - cores["own"], 2),
            transactions_per_second=round(sum(t["count"] for t in transactions) / seconds, 1),
            transaction_mean_ms=round(max(t["mean_ms"] for t in transactions), 2),
            frames=b["frames"] - a["frames"], pushed_mib=round((b["bytes"] - a["bytes"]) / 2**20, 1),
            memory_mib=round(max(m["orbit_memory_bytes"] for m in b["metrics"]) / 2**20, 1),
            server_errors=int(sum(y["orbit_server_errors_total"] - x["orbit_server_errors_total"]
                                  for x, y in zip(a["metrics"], b["metrics"]))))


async def limited(jobs, width):
    """最多同时执行 width 个任务，返回各任务的结果。"""
    gate = asyncio.Semaphore(width)

    async def run(job):
        async with gate:
            return await job
    return await asyncio.gather(*(run(job) for job in jobs))


async def saturate(fleet, seconds, width=64):
    """用固定数量的并发请求连续续约，测量单位时间内最多能处理多少次心跳。"""
    end, times = time.perf_counter() + seconds, []

    async def worker(number):
        # 每条连接只由一个任务使用。
        for index in itertools.cycle(range(number, len(fleet.links), width)):
            if time.perf_counter() >= end:
                break
            started = time.perf_counter()
            status, _ = await fleet.links[index].call("POST", HEARTBEAT, fleet.instances[index])
            times.append((time.perf_counter() - started) * 1000)
            if status != 200:
                fleet.failures[f"saturate {status}"] += 1
    await asyncio.gather(*(worker(i) for i in range(min(width, len(fleet.links)))))
    return dict(per_second=round(len(times) / seconds, 1), **percentiles(times))


async def exercise(nodes, token, args):
    fleet = Fleet(nodes, token, args)
    result = dict(workload={key: value for key, value in vars(args).items()}, nodes=len(nodes))
    lag = asyncio.create_task(fleet.watch_lag())

    usage, started = Usage(fleet), time.perf_counter()
    stop, beats = asyncio.Event(), []

    async def join(index):
        elapsed = await fleet.register(index)
        beats.append(asyncio.create_task(fleet.heartbeat(index, stop)))
        return elapsed
    times = await limited([join(i) for i in range(args.instances)], args.concurrency)
    elapsed = time.perf_counter() - started
    result["register"] = dict(per_second=round(args.instances / elapsed, 1), **percentiles(times), **usage.report())

    usage, ready = Usage(fleet), asyncio.Semaphore(0)
    started = time.perf_counter()
    streams = [asyncio.create_task(fleet.subscribe(i, ready)) for i in range(args.subscribers)]
    async with asyncio.timeout(120):
        for _ in streams:
            await ready.acquire()
    report, ended = usage.report(), time.perf_counter()
    result["subscribe"] = dict(**percentiles(fleet.first_frames), **report,
                               heartbeat=await fleet.beats_between(started, ended))

    async def phase(name, work):
        fleet.lag.clear()
        measured, begin = Usage(fleet), time.perf_counter()
        await work
        report, end = measured.report(), time.perf_counter()
        result[name] = dict(client_lag=percentiles(fleet.lag), **report, heartbeat=await fleet.beats_between(begin, end))

    # .NET 启动后会陆续编译常用的代码。等编译结束再测量，平稳期的耗时和处理器用量才准确。
    await asyncio.sleep(args.warmup)
    await phase("steady", asyncio.sleep(args.seconds))

    if args.reconnect:
        await phase("reconnect", fleet.reconnect())
        result["reconnect"]["list"] = percentiles(fleet.rejoined)

    async def rolling():
        """在指定时间内均匀更换一部分实例，模拟滚动发布。"""
        count, changes = max(1, args.instances * args.replace // 100), []
        begin = time.perf_counter()
        for number, index in enumerate(random.sample(range(args.instances), count)):
            await asyncio.sleep(max(0, begin + number * args.seconds / count - time.perf_counter()))
            changes.append(asyncio.create_task(fleet.replace(index, 1)))
        changes = await asyncio.gather(*changes)
        deadline = time.perf_counter() + 30
        while any(change.waiting for change in changes) and time.perf_counter() < deadline:
            await asyncio.sleep(0.05)
        result["missed"] = sum(len(change.waiting) for change in changes)
    if args.subscribers and args.replace:
        await phase("rolling", rolling())
        result["rolling"]["notify"] = percentiles(fleet.notify)

    if args.crash:
        count = args.instances * args.crash // 100
        fleet.paused.update(random.sample(range(args.instances), count))
        await phase("crash", asyncio.sleep(34))
        _, body = await fleet.links[0].call("GET", DISCOVERY + "?" + urlencode(
            dict(namespaceId=NAMESPACE, group="load", service="service-0000")))
        expected = sum(1 for i in range(0, args.instances, args.services) if i not in fleet.paused)
        require(len(json.loads(body)["items"]) == expected, "失联实例没有按时移除，或正常实例被误删")

    stop.set()
    for task in beats + [lag]:
        task.cancel()
    await asyncio.gather(*beats, lag, return_exceptions=True)
    for link in fleet.links:
        link.close()
    fleet.paused = set()
    if not args.crash:
        measured = Usage(fleet)
        result["saturation"] = dict(await saturate(fleet, 5), **measured.report())
    result["disconnects"] = fleet.disconnects
    for task in streams:
        task.cancel()
    await asyncio.gather(*streams, return_exceptions=True)
    result.update(failures=dict(fleet.failures), false_alarms=fleet.false_alarms)
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    for name, default in dict(instances=1000, services=100, subscribers=1000, nodes=1, seconds=15,
                              concurrency=100, replace=10, crash=0, spread=2000, warmup=12).items():
        parser.add_argument("--" + name, type=int, default=default)
    parser.add_argument("--full", action="store_true", help="每次变更都接收完整列表，与不支持增量的客户端一致")
    parser.add_argument("--all", action="store_true", help="每个订阅者按模式订阅全部服务")
    parser.add_argument("--plain", action="store_true", help="不接受压缩后的事件流")
    parser.add_argument("--reconnect", action="store_true", help="同时断开全部订阅，测量集中重连。--spread 为首次重连的最长等待毫秒数")
    args = parser.parse_args()
    if not (1 <= args.services <= args.instances <= 60000 and 0 <= args.replace <= 100 and 0 <= args.crash <= 100
            and 1 <= args.subscribers <= 60000 and 1 <= args.nodes <= 5 and args.seconds >= 6 and args.concurrency >= 1
            and args.spread >= 100 and args.warmup >= 0):
        parser.error("请检查参数范围。服务数不能超过实例数，测量时间至少 6 秒。")
    require(DLL.is_file(), "请先执行 dotnet build Orbit.slnx -c Release")
    soft, hard = resource.getrlimit(resource.RLIMIT_NOFILE)
    resource.setrlimit(resource.RLIMIT_NOFILE, (hard, hard))
    with tempfile.TemporaryDirectory() as data:
        nodes = [Node(data, NAMESPACE, f"fleet-{i}") for i in range(args.nodes)]
        try:
            for node in nodes:
                node.start(Orbit__NodeHeartbeatMs="2000", Orbit__NodeTimeoutMs="10000",
                           Orbit__UnhealthyAfterMs="15000", Orbit__ExpireAfterMs="30000")
            grant = dict(namespaceId=NAMESPACE, group="load", resource="service", name="*", access="write")
            token = nodes[0].call("POST", API + "/accounts", dict(username="fleet", kind="service", grants=[grant]),
                                  status=201)["token"]
            print(json.dumps(asyncio.run(exercise(nodes, token, args)), indent=1))
        finally:
            for node in nodes:
                node.stop()


if __name__ == "__main__":
    main()
