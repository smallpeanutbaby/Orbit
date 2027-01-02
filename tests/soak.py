"""长时间运行与故障注入。先构建 Release，再运行 python3 tests/soak.py [--minutes 1]。

两个节点持续处理配置读写、监听、心跳和实例订阅，期间轮流强制结束一个节点、断开数据库、让数据库停止响应。
默认使用临时 SQLite，只测试节点故障。设置 ORBIT_TEST_PROVIDER 和 ORBIT_TEST_CONNECTION_STRING 后加入数据库故障。
客户端使用仓库中的 Python SDK。读取 /proc 统计内存，仅支持 Linux。
"""

import argparse
import itertools
import json
import os
from pathlib import Path
import secrets
import statistics
import sys
import tempfile
import threading
import time

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "sdk" / "python"))
from cluster import ADMIN, Node, RUN, eventually
from orbithub_client import OrbitClient, OrbitError
from outage import Forwarder, through

KEYS, WATCHERS, CLIENTS, INSTANCES = 8, 2, 3, 30
# SDK 声明可以接受多少秒内的内容。其他节点确认的写入，超过这个时间后必须能读到。
RECENT = 1


class Soak:
    def __init__(self, nodes):
        self.nodes, self.stop, self.lock = nodes, threading.Event(), threading.Lock()
        self.problems, self.counts, self.delays = [], dict.fromkeys(("reads", "copies", "writes", "rejected", "notices"), 0), []
        # 各键已经确认写入的最大值，以及每个值开始提交和得到确认的时间。
        self.confirmed, self.sent, self.acknowledged = [0] * KEYS, [{} for _ in range(KEYS)], [{} for _ in range(KEYS)]
        self.behind = 0
        self.seen = [[0] * WATCHERS for _ in range(KEYS)]
        self.smallest, self.listed = None, []
        self.registrations, self.watches = [], []

    def client(self, first=0):
        """first 是优先使用的节点序号。"""
        nodes = self.nodes[first:] + self.nodes[:first]
        return OrbitClient([node.base for node in nodes], "admin", ADMIN, namespace="soak-" + RUN)

    def fail(self, text):
        with self.lock:
            self.problems.append(text)

    def count(self, name):
        with self.lock:
            self.counts[name] += 1

    def write(self, index):
        """每个键只有一个写入者，内容为递增的整数。结果不确定时先读取再决定是否重试。"""
        client, value = self.client(), 1
        while not self.stop.is_set():
            self.sent[index].setdefault(value, time.monotonic())
            try:
                client.put_config(f"key-{index}", str(value))
            except OrbitError as error:
                self.count("rejected")
                if not error.retryable:
                    self.fail(f"写入 key-{index} 被拒绝：{error}")
                    return
                self.stop.wait(0.3)
                continue
            self.acknowledged[index][value] = time.monotonic()
            self.confirmed[index] = value
            self.count("writes")
            value += 1
            self.stop.wait(0.1)

    def read(self, index):
        """读取不能失败，也不能比已确认的内容落后超过 1 秒。副本可以较旧，但须带有时间。"""
        for turn in itertools.count():
            if self.stop.is_set():
                return
            # 轮流从两个节点读取，使一半的读取与写入不在同一个节点。
            client = self.client(turn % 2)
            started, expected = time.monotonic(), self.confirmed[index]
            try:
                config = client.get_config(f"key-{index}")
            except OrbitError as error:
                self.fail(f"读取 key-{index} 失败：{error}")
                self.stop.wait(1)
                continue
            self.count("reads")
            if config.captured_at:
                self.count("copies")
            elif (value := int(config.content)) < expected:
                # 从下一个值得到确认算起，到这次读取开始为止。
                behind = started - self.acknowledged[index][value + 1]
                with self.lock:
                    self.behind = max(self.behind, behind)
                if behind > RECENT:
                    self.fail(f"key-{index} 读到 {value}，已确认 {expected}，落后 {behind:.2f} 秒")
            self.stop.wait(0.05)

    def notice(self, index, watcher, config):
        value = int(config.content) if config else 0
        self.count("notices")
        if value < self.seen[index][watcher]:
            self.fail(f"key-{index} 的通知从 {self.seen[index][watcher]} 退回到 {value}")
        self.seen[index][watcher] = value
        if value in self.sent[index]:
            with self.lock:
                self.delays.append(time.monotonic() - self.sent[index][value])

    def list(self, items):
        self.listed = items
        if len(items) == INSTANCES:
            self.smallest = INSTANCES
        elif self.smallest is not None and len(items) < INSTANCES:
            self.fail(f"实例列表减少到 {len(items)} 个")

    def start(self):
        client = self.client()
        for index in range(KEYS):
            client.put_config(f"key-{index}", "0")
        # 等两个节点都把初始配置放入副本。
        time.sleep(4)
        for index in range(KEYS):
            for watcher in range(WATCHERS):
                self.watches.append(self.client().watch_config(
                    f"key-{index}", lambda config, i=index, w=watcher: self.notice(i, w, config), on_error=self.fail))
        self.watches.append(client.watch_service("orders", self.list, on_error=self.fail))
        clients = [self.client() for _ in range(CLIENTS)]
        for number in range(INSTANCES):
            self.registrations.append(clients[number % CLIENTS].register("orders", f"10.0.0.{number + 1}", 8080, on_error=self.fail))
        self.threads = [threading.Thread(target=work, args=(index,), daemon=True)
                        for index in range(KEYS) for work in (self.write, self.read)]
        for thread in self.threads:
            thread.start()

    def finish(self):
        self.stop.set()
        for thread in self.threads:
            thread.join(30)
        eventually(lambda: all(value == self.confirmed[i] for i in range(KEYS) for value in self.seen[i]),
                   f"监听没有收到最后的内容：{self.seen} {self.confirmed}", 20)
        for node in self.nodes:
            local = OrbitClient(node.base, "admin", ADMIN, namespace="soak-" + RUN)
            for index in range(KEYS):
                eventually(lambda: local.get_config(f"key-{index}").content == str(self.confirmed[index]), "节点之间的内容不一致")
            eventually(lambda: len(local.discover("orders")) == INSTANCES, "实例没有全部恢复", 20)
        # 先停止订阅，后面的注销不应记为实例丢失。
        for item in [*self.watches, *self.registrations]:
            item.close()
        eventually(lambda: not self.client().discover("orders"), "注销后仍有实例")


def usage(node):
    """常驻内存（MB）和打开的文件、连接数。"""
    folder = Path("/proc") / str(node.proc.pid)
    pages = int((folder / "statm").read_text().split()[1])
    return pages * os.sysconf("SC_PAGE_SIZE") / 2**20, len(list((folder / "fd").iterdir()))


def main():
    parser = argparse.ArgumentParser(description="长时间运行与故障注入")
    parser.add_argument("--minutes", type=float, default=1)
    minutes = parser.parse_args().minutes
    provider, connection = os.environ.get("ORBIT_TEST_PROVIDER"), os.environ.get("ORBIT_TEST_CONNECTION_STRING")
    database, settings = None, dict(Orbit__UnhealthyAfterMs="5000", Orbit__ExpireAfterMs="8000")
    if connection:
        target, rewrite = through(connection, provider.lower())
        database = Forwarder(target)
        settings["Orbit__ConnectionString"] = rewrite(database.port)
    with tempfile.TemporaryDirectory() as data:
        cluster = "soak-" + secrets.token_hex(8)
        first, second = nodes = [Node(data, cluster, name) for name in ("first", "second")]
        try:
            for node in nodes:
                if folder := os.environ.get("ORBIT_TEST_LOGS"):
                    node.log = open(Path(folder) / f"{node.name}.log", "ab")
                node.start(**settings)
            soak = Soak(nodes)
            soak.start()
            samples, faults = [], dict.fromkeys(("crash", "down", "hung") if database else ("crash",), 0)
            deadline = time.monotonic() + minutes * 60
            for fault in itertools.cycle(faults):
                # 平稳运行一段时间后记录资源占用。第二个节点全程不重启，用来发现泄漏。
                time.sleep(4)
                samples.append(usage(second))
                if time.monotonic() > deadline or len(soak.problems) > 20:
                    break
                faults[fault] += 1
                if fault == "crash":
                    first.stop(crash=True)
                    time.sleep(2)
                    first.start(url=first.base, **settings)
                else:
                    # 超过实例的过期时间。恢复后列表仍须完整，应用有时间重新续约。
                    database.switch(fault)
                    time.sleep(10)
                    database.switch("up")
            time.sleep(4)
            soak.finish()
            half = len(samples) // 2
            # 前后两半各取峰值，客户端在节点间切换造成的波动不算增长。
            memory, handles = ([max(row[i] for row in part) for part in (samples[:half] or samples, samples[half:])]
                               for i in range(2))
            if memory[1] > memory[0] * 1.3 + 30:
                soak.fail(f"内存从 {memory[0]:.0f} MB 增长到 {memory[1]:.0f} MB")
            if handles[1] > handles[0] * 1.3 + 30:
                soak.fail(f"打开的句柄从 {handles[0]} 个增长到 {handles[1]} 个")
            if database and not soak.counts["copies"]:
                soak.fail("数据库中断期间没有使用副本")
            delays = sorted(soak.delays)
            print(json.dumps(dict(provider=provider or "SQLite", minutes=minutes, faults=faults, **soak.counts,
                                  noticeMsP50=round(statistics.median(delays) * 1000), noticeSecondsMax=round(delays[-1], 1),
                                  behindMsMax=round(soak.behind * 1000),
                                  memoryMb=[round(size) for size in memory], handles=handles), ensure_ascii=False))
        finally:
            for node in nodes:
                node.stop()
            if database:
                database.close()
    print("\n".join(soak.problems[:20]) or "OK")
    sys.exit(bool(soak.problems))


if __name__ == "__main__":
    main()
