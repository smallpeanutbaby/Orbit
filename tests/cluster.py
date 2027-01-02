"""构建 Release 后运行 python3 tests/cluster.py。

启动三个真实进程。默认共享临时 SQLite 文件；若显式设置 ORBIT_TEST_PROVIDER 和 ORBIT_TEST_CONNECTION_STRING，
请仅指向测试数据库。每次随机生成节点和业务键，外部库会保留测试记录。
"""

from concurrent.futures import ThreadPoolExecutor, TimeoutError
from http.client import HTTPException
from http.cookiejar import CookieJar
import itertools
import os
from pathlib import Path
import secrets
import socket
import sqlite3
import subprocess
import tempfile
import threading
import time
import unittest
from urllib.error import URLError
from urllib.request import ProxyHandler, Request, build_opener

from orbit_http import (
    CLUSTERS, CONFIGS, DISCOVERY, HEARTBEAT, HISTORY, INSTANCES, NAMESPACES, OVERVIEW,
    SESSION, WATCH, request,
)


PROJECT = Path(__file__).resolve().parents[1] / "src" / "Orbit"
DLL = PROJECT / "bin" / "Release" / "net10.0" / "Orbit.dll"
ADMIN, WRITER, READER = (secrets.token_hex(24) for _ in range(3))
RUN = secrets.token_hex(6)


class Node:
    def __init__(self, data, cluster, name):
        self.cluster = cluster
        self.name = f"{name}-{RUN}"
        self.data = data
        self.proc = None
        # 需要检查服务端日志的用例可改为打开的文件。
        self.log = None

    # 隔离应用环境并为每个节点选择回环端口，显式测试库配置优先。指定 url 时在原地址重启。
    def start(self, url=None, **settings):
        if url is None:
            with socket.socket() as sock:
                sock.bind(("127.0.0.1", 0))
                url = f"http://127.0.0.1:{sock.getsockname()[1]}"
        self.base = url
        base = {k: v for k, v in os.environ.items() if not k.lower().startswith("orbit__")}
        if os.environ.get("ORBIT_TEST_PROVIDER"):
            base["Orbit__Provider"] = os.environ["ORBIT_TEST_PROVIDER"]
            base["Orbit__ConnectionString"] = os.environ["ORBIT_TEST_CONNECTION_STRING"]
        env = dict(base, ASPNETCORE_URLS=self.base, Orbit__Mode="Cluster",
                   Orbit__ClusterId=self.cluster, Orbit__NodeId=self.name,
                   Orbit__DataDirectory=self.data, Orbit__NodeHeartbeatMs="600",
                   Orbit__NodeTimeoutMs="3000", Orbit__UnhealthyAfterMs="1800",
                   Orbit__ExpireAfterMs="4500", Orbit__AdminToken=ADMIN,
                   Orbit__WriterToken=WRITER, Orbit__ReaderToken=READER)
        env.update(settings)
        self.proc = subprocess.Popen([os.environ.get("DOTNET", "dotnet"), str(DLL)],
                                     cwd=PROJECT, env=env, stdout=self.log or subprocess.DEVNULL)
        # 数据库繁忙时，首次连接可能用满驱动默认的 15 秒，之后服务会自动重试。
        deadline = time.monotonic() + 45
        while self.proc.poll() is None and time.monotonic() < deadline:
            try:
                # 机器繁忙时节点可能还没续约成功，此时返回 503，应继续等待。
                if self.call("GET", "/health", token=None, status=None) == 200:
                    return
            except (URLError, OSError):
                pass
            time.sleep(0.08)
        self.stop()
        raise RuntimeError(f"{self.name} 未就绪，检查 Release 构建和测试数据库")

    # 区分强制终止和正常退出，用于验证节点离线与重启。
    def stop(self, crash=False):
        if self.proc is not None and self.proc.poll() is None:
            if crash:
                self.proc.kill()
            else:
                self.proc.terminate()
            try:
                self.proc.wait(timeout=5)
            except subprocess.TimeoutExpired:
                self.proc.kill()
                self.proc.wait()

    # 默认以管理员身份调用，可切换为普通角色、浏览器会话或匿名请求。
    def call(self, method, path, values=None, *, token=ADMIN, **options):
        return request(self.base, method, path, values, token=token, **options)

    def get(self, path, values=None, **options):
        return self.call("GET", path, values, **options)


def eventually(check, message, timeout=8):
    deadline = time.monotonic() + timeout
    while not check():
        if time.monotonic() > deadline:
            raise AssertionError(message)
        time.sleep(0.10)


class ClusterTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        if not DLL.is_file():
            raise FileNotFoundError("请先执行 dotnet build Orbit.slnx -c Release")
        data = tempfile.TemporaryDirectory()
        cls.addClassCleanup(data.cleanup)
        cls.a = Node(data.name, "alpha", "alpha-1")
        cls.peer = Node(data.name, "alpha", "alpha-2")
        cls.b = Node(data.name, "beta", "beta-1")
        # 先等首个节点完成建表，避免把并发迁移混入业务一致性测试。
        for node in (cls.a, cls.peer, cls.b):
            cls.addClassCleanup(node.stop)
            node.start()

    # 先确认实际数据库驱动和账号范围，防止误用 SQLite 跑外部库验收。
    def test_provider_and_authority(self):
        requested = os.environ.get("ORBIT_TEST_PROVIDER", "SQLite")
        current = self.a.get(OVERVIEW)
        self.assertEqual(current["provider"].lower(), requested.lower())
        self.a.call("GET", OVERVIEW, token=READER, headers={"X-Orbit-Cluster": "beta"}, status=403, code="admin_required")
        self.a.call("GET", OVERVIEW, headers={"X-Orbit-Cluster": "missing-" + RUN}, status=404, code="cluster_not_found")
        self.a.call("GET", OVERVIEW, token="incorrect", status=401, code="authentication_required")
        self.assertEqual({row["clusterId"] for row in self.a.get(CLUSTERS, token=WRITER)}, {"alpha"})

    # 同时检查 Cookie、角色、空间隔离、操作审计和删除约束。
    def test_auth_and_namespaces(self):
        browser = CookieJar()
        self.a.call("GET", OVERVIEW, cookies=browser, status=401)
        login = self.a.call("POST", SESSION, dict(username="admin", password=ADMIN), cookies=browser)
        self.assertEqual(login, {"username": "admin", "role": "admin"})
        self.assertTrue(any(cookie.has_nonstandard_attr("httponly") or
                            cookie.has_nonstandard_attr("HttpOnly") for cookie in browser))
        ns = dict(namespaceId="team-" + RUN)
        definition = dict(ns, description="共享配置测试")
        for token in (READER, WRITER):
            self.a.call("PUT", NAMESPACES, definition, token=token, status=403, code="admin_required")
        self.a.call("PUT", NAMESPACES, definition, cookies=browser, status=204)
        self.assertIn(ns["namespaceId"], self.peer.get(OVERVIEW)["namespaces"])
        self.assertNotIn(ns["namespaceId"], self.b.get(OVERVIEW)["namespaces"])

        cfg = dict(ns, key="roles", group="test")
        host = dict(ns, service="orders", ip="127.0.0.1", port=9001)
        self.a.call("PUT", CONFIGS, dict(cfg, content="v1"), token=WRITER)
        self.a.call("POST", INSTANCES, dict(host, ephemeral=False), token=WRITER, status=201)
        self.peer.call("PUT", CONFIGS, dict(cfg, content="v2"), token=READER, status=403, code="permission_denied")
        self.peer.call("DELETE", INSTANCES, host, token=READER, status=403)
        self.assertEqual(self.peer.get(CONFIGS, cfg, token=READER)["content"], "v1")
        self.assertEqual(self.peer.get(INSTANCES, host, token=READER)["port"], 9001)
        events = self.peer.get(OVERVIEW, ns)["events"]
        self.assertTrue({"config.publish", "instance.register"} <=
                        {event["action"] for event in events})
        self.a.call("DELETE", NAMESPACES, ns, status=409, code="namespace_not_empty")
        self.peer.call("DELETE", CONFIGS, cfg, token=WRITER, status=204)
        self.a.call("DELETE", NAMESPACES, ns, status=409)
        self.peer.call("DELETE", INSTANCES, host, token=WRITER, status=204)
        self.a.call("DELETE", NAMESPACES, ns, cookies=browser, status=204)
        self.assertNotIn(ns["namespaceId"], self.peer.get(OVERVIEW)["namespaces"])
        self.a.call("DELETE", NAMESPACES, ns, status=404, code="namespace_not_found")
        self.a.call("DELETE", SESSION, cookies=browser, status=204)
        self.a.call("GET", OVERVIEW, cookies=browser, status=401)

    # 滚动升级和扩容时，新节点会检查表结构，不能锁住其他节点正在写入的表。
    def test_starting_nodes_do_not_interrupt_writes(self):
        busy = threading.Event()
        busy.set()

        def publish(worker):
            count = 0
            while busy.is_set():
                key = dict(key=f"{worker}-{count}", group="rolling-" + RUN, content="x", expectedRevision=0)
                self.a.call("PUT", CONFIGS, key)
                self.a.call("POST", CONFIGS + "/releases", dict(key, key="new-" + key["key"]))
                count += 1
            return count

        with tempfile.TemporaryDirectory() as data, ThreadPoolExecutor(8) as pool:
            tasks = [pool.submit(publish, worker) for worker in range(8)]
            try:
                for index in range(5):
                    node = Node(data if os.environ.get("ORBIT_TEST_PROVIDER") else self.a.data, "alpha", f"rolling-{index}")
                    try:
                        node.start()
                    finally:
                        node.stop()
            finally:
                busy.clear()
            self.assertTrue(all(task.result() for task in tasks))

    # 不同命名空间和集群的数据在同一张表中，写入时不能互相等待，更不能因死锁失败。
    def test_namespaces_write_independently(self):
        deadline = time.monotonic() + 5

        def write(worker):
            node, ns, count = (self.a, self.b)[worker % 2], f"parallel-{worker}-{RUN}", 0
            while time.monotonic() < deadline:
                key = dict(namespaceId=ns, key=f"key-{count % 3}")
                current = node.get(CONFIGS + "/list", dict(namespaceId=ns))["items"]
                revision = next((item["revision"] for item in current if item["key"] == key["key"]), 0)
                saved = node.call("PUT", CONFIGS, dict(key, content=str(count), expectedRevision=revision))
                node.call("POST", CONFIGS + "/releases", dict(key, key="new-" + str(count), content="x", expectedRevision=0))
                hosts = [dict(namespaceId=ns, service="orders", ip="127.0.0.1", port=port, ephemeral=False)
                         for port in range(8000 + count * 5, 8005 + count * 5)]
                node.call("POST", INSTANCES + "/batch", dict(action="register", items=hosts))
                self.assertGreater(saved["revision"], revision)
                count += 1
            return count

        with ThreadPoolExecutor(12) as pool:
            self.assertTrue(all(pool.map(write, range(12))))

    # 重建同名空间后不能读到旧正文。其他空间、其他集群的同名键与本空间的审计不受影响。
    def test_deleted_namespace_leaves_no_history(self):
        ns = dict(namespaceId="reused-" + RUN)
        other = dict(namespaceId="kept-" + RUN)
        key = dict(key="database")
        listing, releases = CONFIGS + "/list", CONFIGS + "/releases"
        self.a.call("PUT", NAMESPACES, ns, status=204)
        for node, space in ((self.a, ns), (self.a, other), (self.b, ns)):
            node.call("PUT", CONFIGS, dict(space, **key, content="old-secret"))
            node.call("DELETE", CONFIGS, dict(space, **key), status=204)
        proposal = self.a.call("POST", releases, dict(ns, **key, content="old-draft", expectedRevision=0,
                                                      percentage=100), token=WRITER)
        self.a.call("DELETE", NAMESPACES, ns, status=409)
        self.a.call("POST", f"{releases}/{proposal['id']}/reject?namespaceId={ns['namespaceId']}")

        self.peer.call("DELETE", NAMESPACES, ns, status=204)
        self.a.call("PUT", NAMESPACES, ns, status=204)
        for node in (self.a, self.peer):
            self.assertEqual(node.get(listing, dict(ns, deleted="true"))["total"], 0)
            self.assertEqual(node.get(HISTORY, dict(ns, **key))["items"], [])
            self.assertEqual(node.get(releases, ns)["items"], [])
        for node, space in ((self.a, other), (self.b, ns)):
            self.assertEqual([row["content"] for row in node.get(HISTORY, dict(space, **key))["items"]], ["old-secret"])
        self.assertTrue({"config.publish", "release.reject", "namespace.delete"} <=
                        {event["action"] for event in self.a.get(OVERVIEW, ns)["events"]})
        published = self.a.call("PUT", CONFIGS, dict(ns, **key, content="new", expectedRevision=0))
        self.assertEqual(self.peer.get(CONFIGS, dict(ns, **key))["revision"], published["revision"])

    # 注册、发现和恢复心跳分别走不同节点。
    def test_cross_node_registry(self):
        service = dict(service="catalog-" + RUN, group="retail")
        host = dict(service, ip="127.0.0.1", port=9100, zone="east")
        for port, area, enabled in ((9101, "east", False), (9102, "west", True)):
            self.a.call("POST", INSTANCES, dict(host, port=port, zone=area,
                                                enabled=enabled, ephemeral=False), status=201)

        def ports(node, **options):
            rows = node.get(DISCOVERY, dict(service, **options))["items"]
            return sorted(row["port"] for row in rows)

        # 先用持久实例验证过滤和集群隔离，避免把首次查询及其他集群的耗时计入临时租约。
        self.assertEqual(ports(self.peer), [9101, 9102])
        self.assertEqual(ports(self.peer, zones="east", availableOnly="true"), [])
        self.assertEqual(ports(self.peer, zones="west", availableOnly="true"), [9102])
        self.assertEqual(ports(self.b), [])

        # 注册后立即从另一节点检查健康实例。后续验证不续约时的摘除、心跳恢复和注销。
        self.a.call("POST", INSTANCES, dict(host, ephemeral=True), status=201)
        self.assertEqual(ports(self.peer, zones="east", availableOnly="true"), [9100])
        self.assertEqual(ports(self.peer), [9100, 9101, 9102])
        self.assertEqual(ports(self.b), [])
        self.assertEqual(ports(self.peer, zones="west", availableOnly="true"), [9102])
        eventually(lambda: ports(self.peer, availableOnly="true") == [9102],
                   "节点未根据租约过滤失去心跳的实例")
        self.assertFalse(self.a.get(INSTANCES, host)["healthy"])
        beat = self.peer.call("POST", HEARTBEAT, host, token=WRITER)
        self.assertGreater(beat["intervalMs"], 0)
        self.assertEqual(ports(self.a, zones="east,west", availableOnly="true"), [9100, 9102])
        self.peer.call("DELETE", INSTANCES, host, status=204)
        self.assertEqual(ports(self.a), [9101, 9102])
        self.a.call("POST", HEARTBEAT, host, status=404)

    # 监听方和发布方位于两个进程。另一个集群的同名配置变化不能唤醒本集群监听。
    def test_config_watch_and_cluster_isolation(self):
        key = dict(namespaceId="public", key="palette-" + RUN, group="shop")
        initial = self.a.call("PUT", CONFIGS, dict(key, content="blue"))
        self.b.call("GET", CONFIGS, key, status=404)
        self.b.call("PUT", CONFIGS, dict(key, content="green"))
        self.assertEqual(self.peer.get(CONFIGS, key), initial)
        select_beta = {"X-Orbit-Cluster": "beta"}
        self.assertEqual(self.a.get(CONFIGS, key, headers=select_beta)["content"], "green")
        self.assertEqual(self.a.get(OVERVIEW, headers=select_beta)["clusterId"], "beta")

        probe = {"items": [dict(key, revision=initial["revision"])], "timeoutMs": 7000}
        with ThreadPoolExecutor(max_workers=1) as pool:
            listener = pool.submit(self.peer.call, "POST", WATCH, probe, token=READER)
            with self.assertRaises(TimeoutError):
                listener.result(timeout=0.25)
            self.b.call("PUT", CONFIGS, dict(key, content="amber"))
            with self.assertRaises(TimeoutError):
                listener.result(timeout=0.35)
            latest = self.a.call("PUT", CONFIGS, dict(key, content="red"))
            self.assertEqual(listener.result(timeout=4)["changes"],
                             [dict(key, revision=latest["revision"], deleted=False)])
        self.assertEqual(self.peer.get(CONFIGS, key)["content"], "red")
        self.assertEqual(self.b.get(CONFIGS, key)["content"], "amber")

    def test_cross_node_instance_edit_conflict(self):
        """控制台甲的旧表单不能覆盖乙已提交的新值，也不能用原状态标记注销实例。"""
        key = dict(service="edit-" + RUN, ip="127.0.0.1", port=9123, namespaceId="review-" + RUN)
        self.a.call("POST", INSTANCES, dict(key, ephemeral=False, weight=2), status=201)
        old = self.a.get(OVERVIEW, {"namespaceId": key["namespaceId"]})["instances"][0]["stateTag"]
        form = dict(key, expectedState=old)
        self.assertEqual(self.peer.get(INSTANCES, key)["stateTag"], old)
        self.peer.call("PATCH", INSTANCES, dict(form, weight=5))
        self.a.call("PATCH", INSTANCES, dict(form, weight=2, enabled=False), status=409, code="instance_changed")
        self.a.call("DELETE", INSTANCES, form, status=409, code="instance_changed")
        latest = self.a.get(INSTANCES, key)
        self.assertEqual(latest["weight"], 5)
        self.assertTrue(latest["enabled"])
        self.assertNotEqual(latest["stateTag"], old)
        self.a.call("DELETE", INSTANCES, dict(key, expectedState=latest["stateTag"]), status=204)
        self.peer.call("GET", INSTANCES, key, status=404)

    # 用线程屏障让两个进程基于相同修订号提交，必须恰有一次成功。
    def test_concurrent_writers(self):
        key = dict(key="race-" + RUN, group="test")
        initial = self.a.call("PUT", CONFIGS, dict(key, content="initial", expectedRevision=0))
        revision = self.peer.get(HISTORY, key)["items"][0]["revision"]
        self.assertEqual(revision, initial["revision"])
        barrier = threading.Barrier(2, timeout=5)

        def edit(node):
            barrier.wait()
            changes = dict(key, content=node.name, expectedRevision=revision)
            return node.call("PUT", CONFIGS, changes, token=WRITER, status=None)

        with ThreadPoolExecutor(max_workers=2) as pool:
            codes = list(pool.map(edit, (self.a, self.peer)))
        self.assertEqual(sorted(codes), [200, 409])
        winner = (self.a, self.peer)[codes.index(200)].name
        for node in (self.a, self.peer):
            self.assertEqual(node.get(CONFIGS, key)["content"], winner)
            history = node.get(HISTORY, key)["items"]
            self.assertEqual([item["content"] for item in history], [winner, "initial"])

    # 同时到达的发布会合并成一个事务。每次发布仍有自己的版本和结果，冲突只影响所在的一次，确认后立即能从另一个节点读到。
    def test_concurrent_publishes_keep_their_own_results(self):
        ns = dict(namespaceId="merged-" + RUN)
        shared = dict(ns, key="shared")
        self.a.call("PUT", CONFIGS + "/quota", dict(ns, maxKeys=0, maxBytes=10 ** 9))
        rounds, workers = 12, 16

        def write(worker):
            node, reader = (self.a, self.peer) if worker % 2 else (self.peer, self.a)
            own, revision, saved = dict(ns, key=f"own-{worker}"), 0, []
            for turn in range(rounds):
                content = f"{worker}-{turn}"
                result = node.call("PUT", CONFIGS, dict(own, content=content, expectedRevision=revision), token=WRITER)
                self.assertEqual(result["content"], content)
                self.assertGreater(result["revision"], revision)
                node.call("PUT", CONFIGS, dict(own, content="stale", expectedRevision=revision), status=409)
                revision = result["revision"]
                self.assertEqual(reader.get(CONFIGS, own)["revision"], revision)
                saved.append((node.call("PUT", CONFIGS, dict(shared, content=content))["revision"], content))
                if turn % 4 == 3:
                    node.call("DELETE", CONFIGS, dict(own, expectedRevision=revision), status=204)
                    reader.get(CONFIGS, own, status=404)
                    revision = 0
            final = node.call("PUT", CONFIGS, dict(own, content="final", expectedRevision=revision))
            return saved, final["revision"]

        with ThreadPoolExecutor(workers) as pool:
            results = list(pool.map(write, range(workers)))
        published = sorted(item for saved, _ in results for item in saved)
        self.assertEqual(len({revision for revision, _ in published}), rounds * workers)
        for node in (self.a, self.peer):
            # 每个键只保留最近 30 个版本，并且每个版本的内容与当时的返回一致。
            history = node.get(HISTORY, shared)["items"]
            self.assertEqual([(row["revision"], row["content"]) for row in history], published[:-31:-1])
            for worker, (_, revision) in enumerate(results):
                self.assertEqual(node.get(CONFIGS, dict(ns, key=f"own-{worker}"))["revision"], revision)
        quota = self.a.get(CONFIGS + "/quota", ns)
        self.assertEqual((quota["usedKeys"], quota["usedBytes"]), (workers + 1, workers * 5 + len(published[-1][1])))

    @unittest.skipIf(os.environ.get("ORBIT_TEST_PROVIDER"), "直接检查数据行只使用临时 SQLite")
    def test_expired_instances_are_removed(self):
        """服务发现会隐藏过期实例，因此直接检查数据库，确认过期的临时实例被删除，持久实例保留。"""
        service = "expired-" + RUN
        for port, ephemeral in ((9250, True), (9251, True), (9252, False)):
            self.a.call("POST", INSTANCES, dict(service=service, ip="127.0.0.1", port=port, ephemeral=ephemeral), status=201)
        with sqlite3.connect(Path(self.a.data) / "orbit.db") as db:
            query = "SELECT port FROM orbit_hosts WHERE service_name=? ORDER BY port"
            self.assertEqual(len(db.execute(query, (service,)).fetchall()), 3)
            eventually(lambda: db.execute(query, (service,)).fetchall() == [(9252,)], "过期实例没有清理", timeout=15)

    # 清理过期实例时不能锁住正在续约的实例。两者加锁顺序相反时会死锁，心跳返回 503 或节点续约失败。
    def test_expiry_sweep_does_not_conflict_with_heartbeats(self):
        with tempfile.TemporaryDirectory() as data:
            nodes = [Node(data, "sweep-" + RUN, f"sweep-{number}") for number in range(5)]
            try:
                for node in nodes:
                    # 每个节点每 300 毫秒清理一次，远高于默认频率，使冲突在数秒内出现。
                    # 租期与清理冲突无关，使用默认值，避免较慢的机器来不及续约。
                    node.start(Orbit__NodeHeartbeatMs="100", Orbit__UnhealthyAfterMs="15000", Orbit__ExpireAfterMs="30000")
                hosts = [dict(service="sweep", ip="127.0.0.1", port=9300 + number) for number in range(48)]
                for host in hosts:
                    nodes[0].call("POST", INSTANCES, host, status=201)
                deadline, turns = time.monotonic() + 5, itertools.count()

                def beat(_):
                    # 依次续约，使每次心跳都落在最久没有续约的实例上，也就是紧邻清理范围的那一条。
                    while time.monotonic() < deadline:
                        number = next(turns)
                        nodes[number % len(nodes)].call("POST", HEARTBEAT, hosts[number % len(hosts)])

                with ThreadPoolExecutor(max_workers=16) as pool:
                    list(pool.map(beat, range(16)))
                self.assertEqual(len(nodes[0].get(DISCOVERY, dict(service="sweep"))["items"]), len(hosts))
                for node in nodes:
                    metrics = Request(node.base + "/metrics", headers={"Authorization": "Bearer " + ADMIN})
                    with build_opener(ProxyHandler({})).open(metrics, timeout=10) as response:
                        self.assertIn("orbit_renewal_failures_total 0", response.read().decode().splitlines())
            finally:
                for node in nodes:
                    node.stop()

    # 续约、注册和注销都会一次锁定多行。表较小时如果扫描全表来查找这些行，几批写入就会互相等待。
    def test_batches_do_not_conflict_with_each_other(self):
        spaces = [f"batch-{number}-{RUN}" for number in range(6)]

        def hosts(ns, first, count):
            return [dict(namespaceId=ns, service=f"batch-{port % 5}", ip="127.0.0.1", port=port) for port in range(first, first + count)]

        with tempfile.TemporaryDirectory() as data:
            nodes = [Node(data, "batch-" + RUN, f"batch-{number}") for number in range(2)]
            try:
                for node in nodes:
                    # 租期与写入冲突无关，使用默认值，避免较慢的机器来不及续约。
                    node.start(Orbit__UnhealthyAfterMs="15000", Orbit__ExpireAfterMs="30000")
                steady = [host for ns in spaces for host in hosts(ns, 20000, 5)]
                for ns in spaces:
                    nodes[0].call("POST", INSTANCES + "/batch", dict(action="register", items=hosts(ns, 20000, 5)))
                deadline, turns = time.monotonic() + 5, itertools.count()

                def beat(_):
                    while time.monotonic() < deadline:
                        number = next(turns)
                        nodes[number % 2].call("POST", HEARTBEAT, steady[number * 7 % len(steady)])

                def replace(worker):
                    items = hosts(spaces[worker], 21000, 40)
                    while time.monotonic() < deadline:
                        for action in ("register", "remove"):
                            nodes[worker % 2].call("POST", INSTANCES + "/batch", dict(action=action, items=items))

                with ThreadPoolExecutor(18) as pool:
                    for done in [pool.submit(beat, worker) for worker in range(12)] + [pool.submit(replace, worker) for worker in range(6)]:
                        done.result()
            finally:
                for node in nodes:
                    node.stop()

    # 验证节点失联与重新加入，并检查重启后持久数据仍可读。
    def test_node_liveness_and_persistence(self):
        def seen(node, online):
            return any(row["nodeId"] == self.peer.name and row["clusterId"] == "alpha"
                       and row["lastSeen"] > 0 and row["online"] == online
                       for row in node.get(OVERVIEW)["nodes"])

        eventually(lambda: seen(self.a, True), "未发现同集群节点")
        self.assertFalse(seen(self.b, True))
        overview = self.a.get(OVERVIEW)
        self.assertEqual(overview["nodeId"], self.a.name)
        self.assertEqual(overview["clusterId"], "alpha")
        self.assertTrue(overview["provider"])
        clusters = {c["clusterId"]: c for c in self.a.get(CLUSTERS)}
        for name, minimum in (("alpha", 2), ("beta", 1)):
            self.assertGreaterEqual(clusters[name]["onlineNodes"], minimum)
            self.assertGreaterEqual(clusters[name]["totalNodes"], clusters[name]["onlineNodes"])

        key = dict(key="durable-" + RUN, group="test")
        host = dict(service="durable-" + RUN, ip="127.0.0.1", port=9200)
        self.peer.call("PUT", CONFIGS, dict(key, content="saved"))
        self.peer.call("POST", INSTANCES, dict(host, ephemeral=False), status=201)
        # 直接终止进程，必须依靠数据库中的节点心跳发现离线。
        self.peer.stop(crash=True)
        try:
            eventually(lambda: seen(self.a, False), "节点超时后仍未显示离线")
            self.a.stop()
        finally:
            self.peer.start()
            if self.a.proc.poll() is not None:
                eventually(lambda: not any(row["nodeId"] == self.a.name and row["online"]
                                           for row in self.peer.get(OVERVIEW)["nodes"]),
                           "等待旧进程的节点租约释放超时")
                self.a.start()
        eventually(lambda: seen(self.a, True), "节点重启后未恢复在线")
        self.assertEqual(self.a.get(CONFIGS, key)["content"], "saved")
        self.assertFalse(self.peer.get(INSTANCES, host)["ephemeral"])

    def stream(self, node, service):
        """打开一条服务订阅，在后台读取。返回的列表依次记录收到的行，连接结束后追加 None。"""
        lines = []
        call = Request(f"{node.base}/api/v1/services/stream?service={service}", headers={"Authorization": "Bearer " + ADMIN})
        response = build_opener(ProxyHandler({})).open(call, timeout=20)

        def read():
            try:
                for line in response:
                    lines.append(line.decode().strip())
            except (OSError, ValueError, AttributeError, HTTPException):
                pass
            lines.append(None)

        threading.Thread(target=read, daemon=True).start()
        self.addCleanup(response.close)
        return lines

    # 迁出期间节点继续处理普通请求，只是不再接收长连接。收到通知的客户端可以立即改连其他节点。
    def test_drain_and_balance(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        nodes = [Node(folder.name, "move-" + RUN, f"move-{i}") for i in range(2)]
        for node in nodes:
            self.addCleanup(node.stop)
            node.start()
        first, second = nodes

        def state(node):
            return next(row for row in second.get(OVERVIEW)["nodes"] if row["nodeId"] == node.name)

        def order(draining):
            first.call("POST", "/api/v1/nodes/drain", dict(nodeId=first.name, draining=draining), status=204)

        streams = [self.stream(first, "orders") for _ in range(6)]
        eventually(lambda: state(first)["streams"] == 6, "没有上报连接数")
        first.call("POST", "/api/v1/nodes/balance", {}, token=WRITER, status=403, code="admin_required")
        moves = {row["nodeId"]: row["move"] for row in second.call("POST", "/api/v1/nodes/balance", {})["items"]}
        self.assertEqual(moves, {first.name: 3, second.name: 0})
        eventually(lambda: sum(lines[-1] is None for lines in streams) == 3, "没有迁出多余的连接")
        for lines in streams:
            self.assertEqual("retry: 200" in lines, lines[-1] is None)
        eventually(lambda: state(first)["streams"] == 3, "连接数没有更新")

        order(True)
        eventually(lambda: all(lines[-1] is None for lines in streams), "没有迁出全部连接")
        eventually(lambda: state(first)["draining"] and state(first)["streams"] == 0, "没有显示迁出状态")
        for path in ("/health", "/health/read"):
            first.call("GET", path, token=None, status=503)
        first.call("GET", "/health/live", token=None)
        first.call("GET", "/api/v1/services/stream", dict(service="orders"), status=503, code="node_not_ready")
        first.call("PUT", CONFIGS, dict(key="still-" + RUN, content="works"))
        second.call("POST", "/api/v1/nodes/drain", dict(nodeId=second.name, draining=True), status=409, code="node_not_movable")
        order(False)
        eventually(lambda: first.call("GET", "/health", token=None, status=None) == 200, "取消后没有恢复")
        self.stream(first, "orders")

    # 收到停止信号后端口继续服务，连接迁完并等满时长才退出。没有设置时长时立即停止。
    @unittest.skipIf(os.name == "nt", "Windows 不能向子进程发送停止信号")
    def test_stop_moves_streams_first(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        node = Node(folder.name, "stop-" + RUN, "stop")
        self.addCleanup(node.stop)
        node.start(Orbit__DrainSeconds="3")
        lines = self.stream(node, "orders")
        started = time.monotonic()
        node.proc.terminate()
        eventually(lambda: lines and lines[-1] is None, "停止前没有迁出连接", 2.5)
        self.assertIn("retry: 200", lines)
        node.call("GET", "/health", token=None, status=503)
        node.call("PUT", CONFIGS, dict(key="late-" + RUN, content="accepted"))
        self.assertEqual(node.proc.wait(20), 0)
        self.assertGreater(time.monotonic() - started, 2.9)
        node.start(node.base)
        self.assertEqual(node.get(CONFIGS, dict(key="late-" + RUN))["content"], "accepted")
        started = time.monotonic()
        node.proc.terminate()
        self.assertEqual(node.proc.wait(20), 0)
        self.assertLess(time.monotonic() - started, 2.5)

    # 进程崩溃后由守护程序立即拉起，旧租约还没有到期。同一个新进程应等待并接管，不能退出。
    def test_crashed_node_restarts_under_the_same_name(self):
        lease = dict(Orbit__NodeTimeoutMs="6000")
        node = Node(self.a.data, "restart-" + RUN, "solo")
        self.addCleanup(node.stop)
        node.start(**lease)
        node.stop(crash=True)
        # 等待期间收到停止信号时正常退出，不留下新的记录。启动耗时取决于机器负载，因此看到等待接管的日志后再停止。
        # Windows 重定向输出时可能丢失中文，只匹配日志类别。
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        output = Path(folder.name) / "waiting.log"
        with ThreadPoolExecutor(1) as pool, output.open("ab") as node.log:
            waiting = pool.submit(node.start, node.base, **lease)
            eventually(lambda: waiting.done() or b"NodeWorker" in output.read_bytes(), "没有等待接管旧记录", 45)
            self.assertFalse(waiting.done(), "旧记录在新进程启动前已到期，或启动失败")
            if os.name != "nt":
                node.proc.terminate()
                self.assertEqual(node.proc.wait(20), 0, "等待接管时没有正常退出")
            else:
                node.proc.kill()
            with self.assertRaises(RuntimeError):
                waiting.result()
        node.log = None
        node.start(node.base, **lease)

        # 原节点仍在运行时，同名的另一个进程必须自行退出，不能影响原节点。
        twin = Node(self.a.data, node.cluster, "solo")
        self.addCleanup(twin.stop)
        started = time.monotonic()
        with self.assertRaises(RuntimeError):
            twin.start(**lease)
        self.assertLess(time.monotonic() - started, 20, "重名的节点没有及时退出")
        self.assertEqual([row["nodeId"] for row in node.get(OVERVIEW)["nodes"] if row["online"]], [node.name])
        self.assertEqual(node.get("/health")["status"], "UP")


if __name__ == "__main__":
    unittest.main(verbosity=2)
