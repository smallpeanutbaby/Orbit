"""节点内存中的配置和实例。构建 Release 后运行 python3 tests/caching.py。

启动共用一个数据库的两个节点，检查声明可以接受 1 秒内内容的读取不会得到更旧的内容，其他读取始终是当前内容。
默认使用临时 SQLite，设置 ORBIT_TEST_PROVIDER 和 ORBIT_TEST_CONNECTION_STRING 后使用外部数据库，并增加数据库中断的用例。
"""
from concurrent.futures import ThreadPoolExecutor
from http.client import HTTPConnection
import json
import os
import secrets
import signal
import tempfile
import threading
import time
import unittest
from urllib.parse import urlencode, urlsplit

from cluster import ADMIN, Node, READER, RUN, WRITER, eventually
from load import scrape
from orbit_http import API, CONFIGS, DISCOVERY, HEARTBEAT, INSTANCES, NAMESPACES, SERVICES

ACCOUNTS = API + "/accounts"
RECENT = {"Cache-Control": "max-age=1"}
# 内容最多在 1 秒前核对过，另外留出请求本身的时间。
LIMIT = 1.0


class Reader:
    """复用一个连接，避免建立连接的时间影响判断。"""

    def __init__(self, node, token=READER, headers=RECENT):
        address = urlsplit(node.base)
        self.link = HTTPConnection(address.hostname, address.port, timeout=15)
        self.headers = dict(headers, Authorization="Bearer " + token)

    def get(self, path, values):
        self.link.request("GET", path + "?" + urlencode(values), headers=self.headers)
        response = self.link.getresponse()
        body = json.loads(response.read())
        return response.status, body, response.headers

    def close(self):
        self.link.close()


class Caching(unittest.TestCase):
    def setUp(self):
        data = tempfile.TemporaryDirectory()
        self.addCleanup(data.cleanup)
        self.data = data.name
        self.cluster = "caching-" + RUN + secrets.token_hex(2)
        self.a, self.b = (Node(self.data, self.cluster, name) for name in ("first", "second"))
        for node in (self.a, self.b):
            self.addCleanup(node.stop)
            node.start()
        self.key = dict(namespaceId="caching-" + secrets.token_hex(4), group="shop", key="color")

    def reader(self, node, **options):
        reader = Reader(node, **options)
        self.addCleanup(reader.close)
        return reader

    def hits(self, node):
        return scrape(node)["orbit_read_cache_hits_total"]

    def warm(self, reader, node, path, values):
        """反复读取，直到由内存响应。"""
        def served():
            before = self.hits(node)
            reader.get(path, values)
            return self.hits(node) > before
        eventually(served, "没有由内存响应")

    def publish(self, node, content, **key):
        return node.call("PUT", CONFIGS, dict(self.key, content=content, **key), token=WRITER)

    def test_only_requests_that_accept_it_use_memory(self):
        """没有声明的请求始终读取数据库，另一个节点刚发布的内容立即可见。"""
        self.publish(self.a, "v0")
        recent = self.reader(self.b)
        strict = [self.reader(self.b, headers=headers) for headers in
                  ({}, {"Cache-Control": "no-cache"}, {"Cache-Control": "max-age=0"}, {"Cache-Control": "max-age=60, no-store"},
                   {"Cache-Control": "max-age=x"}, {"Pragma": "no-cache"})]
        self.warm(recent, self.b, CONFIGS, self.key)
        before = self.hits(self.b)
        for number in range(1, 21):
            self.publish(self.a, f"v{number}")
            for reader in strict:
                self.assertEqual(reader.get(CONFIGS, self.key)[1]["content"], f"v{number}")
        self.assertEqual(self.hits(self.b), before)
        # 声明的上限更长时，同样不返回超过 1 秒没有核对的内容。
        for value in ("max-age=1", "max-age=3600", "private, MAX-AGE=5"):
            self.warm(self.reader(self.b, headers={"Cache-Control": value}), self.b, CONFIGS, self.key)

    def test_writes_are_visible_on_the_same_node_at_once(self):
        """写入返回成功后，同一节点不再返回旧内容。同时有大量读取时也是如此。"""
        service = dict(namespaceId=self.key["namespaceId"], service="orders")
        self.publish(self.a, "0")
        self.a.call("POST", INSTANCES, dict(service, ip="10.0.0.1", port=1, ephemeral=False), status=201)
        recent = self.reader(self.a)
        self.warm(recent, self.a, CONFIGS, self.key)
        self.warm(recent, self.a, DISCOVERY, service)
        stop, failed = threading.Event(), []

        def load(_):
            reader = Reader(self.a)
            while not stop.is_set():
                for path, values in ((CONFIGS, self.key), (DISCOVERY, service)):
                    status = reader.get(path, values)[0]
                    if status not in (200, 404):
                        failed.append(status)
            reader.close()

        with ThreadPoolExecutor(8) as pool:
            tasks = [pool.submit(load, index) for index in range(8)]
            try:
                for number in range(1, 61):
                    if number % 10 == 0:
                        self.a.call("DELETE", CONFIGS, self.key, status=204)
                        status, body, headers = recent.get(CONFIGS, self.key)
                        self.assertEqual(status, 404, (number, body, headers.items()))
                    self.publish(self.a, str(number))
                    self.assertEqual(recent.get(CONFIGS, self.key)[1]["content"], str(number))
                    host = dict(service, ip="10.0.0.2", port=number)
                    self.a.call("POST", INSTANCES, dict(host, ephemeral=False), status=201)
                    self.assertEqual(self.ports(recent, service), [1, number])
                    self.a.call("DELETE", INSTANCES, host, status=204)
                    self.assertEqual(self.ports(recent, service), [1])
            finally:
                stop.set()
            for task in tasks:
                task.result()
        self.assertEqual(failed, [])
        self.assertGreater(self.hits(self.a), 100)

    def ports(self, reader, service, **options):
        return [item["port"] for item in reader.get(DISCOVERY, dict(service, **options))[1]["items"]]

    def watch_staleness(self, writer, readers, path, values, version, seconds=12):
        """一边写入一边读取。每次读取开始前 1 秒就已提交的版本，都不能再读到更旧的。返回各节点落后的最长时间。"""
        committed, stop, problems, worst, served = [(time.monotonic(), 0)], threading.Event(), [], [0.0] * len(readers), [0] * len(readers)

        def read(index):
            reader = Reader(readers[index])
            while not stop.is_set():
                started = time.monotonic()
                status, body, _ = reader.get(path, values)
                if status != 200:
                    problems.append((status, body))
                    continue
                seen, served[index] = version(body), served[index] + 1
                # 读到的版本在多久以前已被取代。
                late = [moment for moment, number in list(committed) if number > seen and moment < started]
                if late:
                    worst[index] = max(worst[index], started - late[0])
                    if started - late[0] > LIMIT:
                        problems.append(f"读到 {seen}，{started - late[0]:.2f} 秒前已有更新的版本")
            reader.close()

        with ThreadPoolExecutor(len(readers)) as pool:
            tasks = [pool.submit(read, index) for index in range(len(readers))]
            try:
                number, deadline = 0, time.monotonic() + seconds
                while time.monotonic() < deadline:
                    number += 1
                    writer(number)
                    committed.append((time.monotonic(), number))
                    # 既有连续的写入，也有足够长的间隔让内存中的内容被用到。
                    time.sleep((0, 0.05, 0.7)[number % 3])
            finally:
                stop.set()
            for task in tasks:
                task.result()
        self.assertEqual(problems[:5], [])
        self.assertGreater(min(served), 50)
        return max(worst)

    def test_other_nodes_are_at_most_one_second_behind(self):
        """在一个节点持续发布和修改实例，另一个节点返回的内容不会落后 1 秒以上。"""
        self.publish(self.a, "0")
        service = dict(namespaceId=self.key["namespaceId"], service="orders")
        host = dict(service, ip="10.0.0.1", port=1, ephemeral=False)
        self.a.call("POST", INSTANCES, dict(host, metadata=dict(version="0")), status=201)
        configs = self.watch_staleness(lambda number: self.publish(self.a, str(number)), [self.a, self.b, self.b], CONFIGS, self.key,
                                       lambda body: int(body["content"]))
        instances = self.watch_staleness(
            lambda number: self.a.call("PATCH", INSTANCES, dict(host, metadata=dict(version=str(number)))), [self.a, self.b, self.b],
            DISCOVERY, service, lambda body: int(body["items"][0]["metadata"]["version"]))
        self.assertGreater(self.hits(self.b), 100)
        print(f"\n另一个节点最多落后：配置 {configs * 1000:.0f} 毫秒，实例 {instances * 1000:.0f} 毫秒", flush=True)

    def test_leases_and_health_follow_the_rules(self):
        """续约和失联不写审计。由内存响应的列表，也要在同一时刻去掉失联的实例，并在恢复后重新出现。"""
        service = dict(namespaceId=self.key["namespaceId"], service="orders")
        hosts = [dict(service, ip="10.0.0.1", port=port) for port in (1, 2)]
        for host in hosts:
            self.a.call("POST", INSTANCES, host, status=201)
        beating, stop = {1, 2}, threading.Event()

        def beat():
            while not stop.wait(0.4):
                for host in hosts:
                    if host["port"] in beating:
                        self.a.call("POST", HEARTBEAT, host)

        thread = threading.Thread(target=beat, daemon=True)
        thread.start()
        self.addCleanup(thread.join)
        self.addCleanup(stop.set)
        reader, strict = self.reader(self.b), self.reader(self.b, headers={})
        self.warm(reader, self.b, DISCOVERY, dict(service, availableOnly="true"))

        # 失联上限为 1.8 秒。两种读取先后执行，差异只允许出现在状态变化的瞬间。
        def compare(seconds):
            differ, deadline = 0, time.monotonic() + seconds
            while time.monotonic() < deadline:
                recent = self.ports(reader, service, availableOnly="true")
                current = self.ports(strict, service, availableOnly="true")
                differ = differ + 1 if recent != current else 0
                self.assertLess(differ, 3, (recent, current))
                time.sleep(0.02)
            return current

        self.assertEqual(compare(3), [1, 2])
        beating.discard(2)
        self.assertEqual(compare(2.6), [1])
        # 失联 1.8 秒之后、4.5 秒过期之前，一次续约就能恢复。
        beating.add(2)
        self.assertEqual(compare(2), [1, 2])

        # 修改保护阈值后，全部不健康的服务仍返回实例。
        self.a.call("PUT", SERVICES + "/settings", dict(service, protectThreshold=0.9))
        beating.discard(1)
        eventually(lambda: self.ports(strict, service, availableOnly="true") == [1, 2] and
                   reader.get(DISCOVERY, dict(service, availableOnly="true"))[1]["protected"], "保护阈值没有生效", 4)
        self.assertEqual(self.ports(reader, service, availableOnly="true"), [1, 2])

    def test_permissions_and_canaries_are_never_remembered(self):
        """撤销权限在另一个节点立即生效。灰度期间按客户端返回各自的版本。"""
        ns = self.key["namespaceId"]
        self.publish(self.a, "blue")
        grants = [dict(namespaceId=ns, group="shop", resource=kind, name="*", access="read") for kind in ("config", "service")]
        name = "web-" + secrets.token_hex(4)
        issued = self.a.call("POST", ACCOUNTS, dict(username=name, kind="service", grants=grants), status=201)
        account, token = issued["account"], issued["token"]
        service = dict(namespaceId=ns, group="shop", service="orders")
        self.a.call("POST", INSTANCES, dict(service, ip="10.0.0.1", port=1, ephemeral=False), status=201)
        allowed = self.reader(self.b, token=token)
        for path, values in ((CONFIGS, self.key), (DISCOVERY, service)):
            self.warm(allowed, self.b, path, values)
            self.assertEqual(self.reader(self.b, token="orb_" + "0" * 64).get(path, values)[0], 401)
        for number in range(10):
            access = [dict(grant, group="other") for grant in grants] if number % 2 == 0 else grants
            account = self.a.call("PUT", f"{ACCOUNTS}/{name}", dict(version=account["version"], enabled=True, grants=access))
            expected = 403 if number % 2 == 0 else 200
            self.assertEqual(allowed.get(CONFIGS, self.key)[0], expected)
            self.assertEqual(allowed.get(DISCOVERY, service)[0], expected)

        stable = self.a.get(CONFIGS, self.key)
        release = self.a.call("POST", CONFIGS + "/releases", dict(self.key, content="green", percentage=0,
            expectedRevision=stable["revision"], targets=dict(labels=dict(env=["test"]))), token=WRITER)
        decide = f"{CONFIGS}/releases/{release['id']}/%s?namespaceId={ns}"
        recent = self.reader(self.a)
        self.warm(recent, self.a, CONFIGS, self.key)
        self.a.call("POST", decide % "approve")
        for _ in range(20):
            self.assertEqual(recent.get(CONFIGS, dict(self.key, labels="env=test"))[1]["content"], "green")
            self.assertEqual(recent.get(CONFIGS, dict(self.key, labels="env=prod"))[1]["content"], "blue")
        other = self.reader(self.b)
        time.sleep(LIMIT)
        for _ in range(20):
            self.assertEqual(other.get(CONFIGS, dict(self.key, labels="env=test"))[1]["content"], "green")
            self.assertEqual(other.get(CONFIGS, self.key)[1]["content"], "blue")
        self.a.call("POST", decide % "promote")
        self.assertEqual(recent.get(CONFIGS, self.key)[1]["content"], "green")
        self.warm(recent, self.a, CONFIGS, self.key)
        self.assertEqual(recent.get(CONFIGS, dict(self.key, labels="env=prod"))[1]["content"], "green")

    def test_deleted_namespace_and_unusual_names(self):
        """名称可以含有斜杠和井号，恢复、克隆和删除都使对应的内容失效。"""
        ns = self.key["namespaceId"]
        self.a.call("PUT", NAMESPACES, dict(namespaceId=ns, description="共享配置测试"), status=204)
        names = [dict(namespaceId=ns, group="a", key="b.c"), dict(namespaceId=ns, group="a.b", key="c"), dict(namespaceId=ns, group="a", key="配置")]
        recent = [self.reader(node) for node in (self.a, self.b)]
        for index, key in enumerate(names):
            first = self.a.call("PUT", CONFIGS, dict(key, content=f"old-{index}"))
            second = self.a.call("PUT", CONFIGS, dict(key, content=f"new-{index}"))
            for reader, node in zip(recent, (self.a, self.b)):
                self.warm(reader, node, CONFIGS, key)
                self.assertEqual(reader.get(CONFIGS, key)[1]["content"], f"new-{index}")
            self.a.call("POST", CONFIGS + "/restore", dict(key, revision=first["revision"], expectedRevision=second["revision"]))
            self.assertEqual(recent[0].get(CONFIGS, key)[1]["content"], f"old-{index}")
            time.sleep(LIMIT)
            self.assertEqual(recent[1].get(CONFIGS, key)[1]["content"], f"old-{index}")
        for key in names:
            self.a.call("DELETE", CONFIGS, key, status=204)
            self.assertEqual(recent[0].get(CONFIGS, key)[0], 404)
        self.a.call("DELETE", NAMESPACES, dict(namespaceId=ns), status=204)
        time.sleep(LIMIT)
        for key in names:
            self.assertEqual(recent[1].get(CONFIGS, key)[0], 404)

    @unittest.skipIf(os.name == "nt", "需要 POSIX 信号")
    def test_paused_or_crashed_nodes_never_serve_old_content(self):
        """节点停顿期间没有核对，恢复后的第一次读取不能使用停顿前的内容。发布节点崩溃不影响另一个节点发现变更。"""
        self.publish(self.a, "0")
        recent = self.reader(self.b)
        for number in range(1, 4):
            self.warm(recent, self.b, CONFIGS, self.key)
            self.b.proc.send_signal(signal.SIGSTOP)
            try:
                time.sleep(0.3)
                self.publish(self.a, str(number))
                time.sleep(LIMIT + 0.2)
            finally:
                self.b.proc.send_signal(signal.SIGCONT)
            self.assertEqual(recent.get(CONFIGS, self.key)[1]["content"], str(number))
        self.warm(recent, self.b, CONFIGS, self.key)
        self.publish(self.a, "last")
        self.a.stop(crash=True)
        time.sleep(LIMIT)
        self.assertEqual(recent.get(CONFIGS, self.key)[1]["content"], "last")

    def test_disabled_and_limited_memory(self):
        """设为 0 后每次都读取数据库。上限较小时保留的内容不超过上限，读取结果不受影响。"""
        self.a.stop()
        self.a.start(Orbit__ReadCacheMb="0")
        self.publish(self.b, "blue")
        recent = self.reader(self.a)
        for _ in range(20):
            self.assertEqual(recent.get(CONFIGS, self.key)[1]["content"], "blue")
            time.sleep(0.05)
        metrics = scrape(self.a)
        self.assertEqual([metrics["orbit_read_cache_" + name] for name in ("hits_total", "misses_total", "items", "bytes")], [0] * 4)

        self.a.stop()
        self.a.start(Orbit__ReadCacheMb="1")
        keys = [dict(self.key, key=f"large-{index}") for index in range(40)]
        for index, key in enumerate(keys):
            self.b.call("PUT", CONFIGS, dict(key, content=str(index) + "x" * 50_000))
        recent = self.reader(self.a)
        recent.get(CONFIGS, self.key)
        time.sleep(0.6)
        for _ in range(3):
            for index, key in enumerate(keys):
                self.assertTrue(recent.get(CONFIGS, key)[1]["content"].startswith(f"{index}x"))
            metrics = scrape(self.a)
            self.assertLessEqual(metrics["orbit_read_cache_bytes"], 1024 * 1024)
            self.assertGreater(metrics["orbit_read_cache_items"], 3)

        self.b.stop()
        with self.assertRaises(RuntimeError):
            self.b.start(Orbit__ReadCacheMb="-1")


@unittest.skipUnless(os.environ.get("ORBIT_TEST_PROVIDER"), "数据库中断测试需要外部数据库")
@unittest.skipIf("(localdb)" in os.environ.get("ORBIT_TEST_CONNECTION_STRING", "").lower(), "LocalDB 只接受命名管道，不能经过 TCP 转发器")
class CachingOutage(unittest.TestCase):
    def test_outage_falls_back_within_a_second(self):
        """数据库失去响应后，内存中的内容最多再用 1 秒，之后改用标明时间的副本。恢复后不返回中断期间被取代的内容。"""
        from outage import Forwarder, through
        provider = os.environ["ORBIT_TEST_PROVIDER"].lower()
        target, rewrite = through(os.environ["ORBIT_TEST_CONNECTION_STRING"], provider)
        data = tempfile.TemporaryDirectory()
        self.addCleanup(data.cleanup)
        cluster = "caching-" + RUN + secrets.token_hex(2)
        link = Forwarder(target)
        self.addCleanup(link.close)
        a, b = (Node(data.name, cluster, name) for name in ("first", "second"))
        for node, settings in ((a, {}), (b, dict(Orbit__ConnectionString=rewrite(link.port)))):
            self.addCleanup(node.stop)
            node.start(**settings)
        key = dict(namespaceId="caching-" + secrets.token_hex(4), group="shop", key="color")
        a.call("PUT", CONFIGS, dict(key, content="0"))
        reader = Reader(b, token=ADMIN)
        self.addCleanup(reader.close)
        number = 0
        for state in ("down", "hung", "down"):
            with self.subTest(state=state):
                time.sleep(4)
                for _ in range(10):
                    reader.get(CONFIGS, key)
                    time.sleep(0.1)
                link.switch(state)
                broken = time.monotonic()
                number += 1
                a.call("PUT", CONFIGS, dict(key, content=str(number)))
                while time.monotonic() < broken + 8:
                    started = time.monotonic()
                    status, body, headers = reader.get(CONFIGS, key)
                    self.assertEqual((status, body["content"]), (200, str(number - 1)))
                    if started > broken + LIMIT:
                        self.assertIsNotNone(headers.get("X-Orbit-Captured-At"), "超过 1 秒没有核对的内容没有标明时间")
                    time.sleep(0.05)
                link.switch("up")
                restored = False
                deadline = time.monotonic() + 25
                while not restored:
                    self.assertLess(time.monotonic(), deadline, "恢复后仍在使用副本")
                    _, body, headers = reader.get(CONFIGS, key)
                    restored = headers.get("X-Orbit-Captured-At") is None
                    if restored:
                        self.assertEqual(body["content"], str(number))
                    time.sleep(0.05)


if __name__ == "__main__":
    unittest.main(verbosity=2)
