"""数据库中断期间读取配置。需要外部数据库，设置 ORBIT_TEST_PROVIDER 和 ORBIT_TEST_CONNECTION_STRING 后运行。

服务端经本地转发器连接数据库。转发器可以断开连接，也可以保持连接而不转发，分别模拟数据库停机和网络失去响应。
"""
import json
import os
import re
import secrets
import socket
import tempfile
import threading
import time
import unittest
from concurrent.futures import ThreadPoolExecutor
from urllib.error import HTTPError
from urllib.parse import urlencode
from urllib.request import ProxyHandler, Request, build_opener

from cluster import ADMIN, Node, READER, RUN, WRITER, eventually
from orbit_http import API, CONFIGS, DISCOVERY, HEARTBEAT, INSTANCES, WATCH

ACCOUNTS = API + "/accounts"
PORTS = dict(postgresql=5432, mysql=3306, sqlserver=1433)
OPEN = build_opener(ProxyHandler({}))


class Forwarder:
    """在本机端口与数据库之间转发，up 正常，down 拒绝，hung 接受连接但不再传输。"""
    def __init__(self, target):
        self.target, self.state, self.links = target, "up", set()
        # 设置后，转发器收到含有此内容的查询时停止响应，让中断正好发生在这条查询上。
        self.freeze_on = None
        self.server = socket.create_server(("127.0.0.1", 0))
        self.port = self.server.getsockname()[1]
        threading.Thread(target=self.accept, daemon=True).start()

    def accept(self):
        while True:
            try:
                client, _ = self.server.accept()
            except OSError:
                return
            if self.state == "down":
                client.close()
                continue
            threading.Thread(target=self.link, args=(client,), daemon=True).start()

    def link(self, client):
        while self.state == "hung":
            time.sleep(0.05)
        if self.state == "down":
            client.close()
            return
        try:
            server = socket.create_connection(self.target, timeout=5)
        except OSError:
            client.close()
            return
        server.settimeout(None)
        self.links |= {client, server}
        for source, sink in ((client, server), (server, client)):
            threading.Thread(target=self.copy, args=(source, sink), daemon=True).start()

    def copy(self, source, sink):
        try:
            while data := source.recv(65536):
                if self.freeze_on and self.freeze_on in data:
                    self.freeze_on, self.state = None, "hung"
                while self.state == "hung":
                    time.sleep(0.05)
                sink.sendall(data)
        except OSError:
            pass
        for item in (source, sink):
            try:
                item.shutdown(socket.SHUT_RDWR)
            except OSError:
                pass

    def switch(self, state):
        self.state = state
        if state == "down":
            for item in list(self.links):
                try:
                    item.shutdown(socket.SHUT_RDWR)
                except OSError:
                    pass
            self.links.clear()

    def close(self):
        self.switch("down")
        self.server.close()


def through(connection, provider):
    """把连接字符串中的地址改为转发器，返回真实地址和改写方法。"""
    parts = [part.split("=", 1) for part in connection.split(";") if part.strip()]
    host, port = "127.0.0.1", PORTS[provider]
    rest = []
    for name, value in parts:
        key = name.strip().lower()
        if key in ("host", "server", "data source"):
            host, _, given = re.sub("^tcp:", "", value.strip()).partition(",")
            port = int(given or port)
        elif key == "port":
            port = int(value)
        else:
            rest.append(f"{name}={value}")

    def rewrite(local):
        where = f"Server=127.0.0.1,{local}" if provider == "sqlserver" else f"Server=127.0.0.1;Port={local}"
        return ";".join([where.replace("Server", "Host") if provider == "postgresql" else where, *rest])
    return (host, port), rewrite


def read(node, key, token, **extra):
    """返回状态码、正文、副本时间和耗时。"""
    request = Request(node.base + CONFIGS + "?" + urlencode(dict(key, **extra)), headers={"Authorization": "Bearer " + token})
    started = time.monotonic()
    try:
        with OPEN.open(request, timeout=25) as response:
            body, status, headers = json.load(response), response.status, response.headers
    except HTTPError as error:
        body, status, headers = error.read(), error.code, error.headers
    return status, body, headers.get("X-Orbit-Captured-At"), time.monotonic() - started


@unittest.skipUnless(os.environ.get("ORBIT_TEST_PROVIDER"), "数据库中断测试需要外部数据库")
class Outage(unittest.TestCase):
    def setUp(self):
        provider = os.environ["ORBIT_TEST_PROVIDER"].lower()
        target, rewrite = through(os.environ["ORBIT_TEST_CONNECTION_STRING"], provider)
        self.data = tempfile.TemporaryDirectory()
        self.addCleanup(self.data.cleanup)
        self.cluster = "outage-" + RUN + secrets.token_hex(2)
        self.link = Forwarder(target)
        self.addCleanup(self.link.close)
        self.node = Node(self.data.name, self.cluster, "outage-a")
        self.addCleanup(self.node.stop)
        self.settings = dict(Orbit__ConnectionString=rewrite(self.link.port))
        self.node.start(**self.settings)
        self.ns = "outage-" + secrets.token_hex(4)
        self.key = dict(namespaceId=self.ns, group="orders", key="limits")

    def probe(self, path):
        try:
            with OPEN.open(self.node.base + path, timeout=10) as response:
                return response.status
        except HTTPError as error:
            return error.code

    def metric(self, name):
        request = Request(self.node.base + "/metrics", headers={"Authorization": "Bearer " + ADMIN})
        with OPEN.open(request, timeout=10) as response:
            found = re.search(rf"^{name} (\d+)$", response.read().decode(), re.MULTILINE)
        return int(found.group(1)) if found else 0

    def decide(self, release, action):
        self.node.call("POST", f"{CONFIGS}/releases/{release['id']}/{action}?namespaceId={self.ns}")

    def test_reads_survive_and_other_requests_fail(self):
        """断开和无响应两种中断下，已授权的读取照常返回，其他请求仍报告数据库不可用，恢复后改读当前值。"""
        stable = self.node.call("PUT", CONFIGS, dict(self.key, content="blue"))
        grants = [dict(namespaceId=self.ns, group="orders", resource="config", name="*", access="read")]
        issued = self.node.call("POST", ACCOUNTS, dict(username="reader-" + secrets.token_hex(3), kind="service", grants=grants),
                                status=201)
        other = self.node.call("POST", ACCOUNTS, dict(username="other-" + secrets.token_hex(3), kind="service",
                                                      grants=[dict(grants[0], group="payments")]), status=201)
        release = self.node.call("POST", CONFIGS + "/releases", dict(self.key, content="green", percentage=0,
            expectedRevision=stable["revision"], targets=dict(labels=dict(env=["test"]))), token=WRITER)
        self.decide(release, "approve")
        token = issued["token"]
        self.assertEqual(read(self.node, self.key, token)[2], None)
        eventually(lambda: self.metric("orbit_outage_copy_configs") >= 1, "没有建立副本")
        time.sleep(3.5)

        for state in ("down", "hung"):
            with self.subTest(state=state):
                self.link.switch(state)
                before = time.time() * 1000
                status, body, captured, elapsed = read(self.node, self.key, token)
                self.assertEqual((status, body), (200, stable))
                self.assertLess(elapsed, 8)
                self.assertIsNotNone(captured)
                self.assertLess(abs(before - int(captured)), 12_000)
                # 已知数据库中断后不再逐个等待。
                self.assertLess(read(self.node, self.key, token)[3], 1)
                self.assertEqual(read(self.node, self.key, token, labels="env=test")[1]["content"], "green")
                self.assertEqual(self.node.get("/api/v1/identity", token=token)["clusterId"], self.cluster)
                # 权限仍然有效。查不到的键和密码不能报告为不存在或未登录，否则客户端会丢弃本地快照。
                self.assertEqual(read(self.node, self.key, other["token"])[0], 403)
                self.assertEqual(read(self.node, dict(self.key, key="missing"), token)[0], 503)
                self.assertEqual(read(self.node, self.key, "orb_" + "0" * 64)[0], 503)
                self.assertEqual(self.probe("/health/live"), 200)
                self.assertEqual(self.probe("/health/read"), 200)
                self.assertEqual(self.node.get("/health/read")["status"], "DEGRADED")
                self.assertEqual(self.probe("/health"), 503)
                self.link.switch("down")
                self.node.call("PUT", CONFIGS, dict(self.key, content="red"), status=503)
                self.node.call("POST", WATCH, dict(items=[dict(self.key, revision=0)], timeoutMs=0), token=READER, status=503)
                eventually(lambda: "outage" in [item["key"] for item in self.node.get("/api/v1/alerts")["items"]], "没有告警")
                self.assertGreater(self.metric("orbit_outage_reads_total"), 0)
                self.link.switch("up")
                eventually(lambda: read(self.node, self.key, token)[2] is None, "恢复后仍在使用副本", timeout=20)
                eventually(lambda: self.probe("/health") == 200, "恢复后没有就绪", timeout=20)
                eventually(lambda: self.node.get("/health/read")["status"] == "UP", "恢复后读取检查仍显示降级")

        # 中断前刚完成的变更必须进入副本，删除的配置不能再被读到。
        self.decide(release, "promote")
        gone = dict(self.key, key="gone")
        self.node.call("PUT", CONFIGS, dict(gone, content="old"))
        time.sleep(4)
        self.node.call("DELETE", CONFIGS, gone, status=204)
        time.sleep(4)
        self.link.switch("down")
        self.assertEqual(read(self.node, self.key, token)[1]["content"], "green")
        self.assertEqual(read(self.node, gone, token)[0], 503)

    def test_concurrent_reads_do_not_wait_for_a_hung_database(self):
        """数据库失去响应的瞬间，读取可能需要新建连接。驱动同步等待网络时，也要按时改用副本。"""
        self.node.call("PUT", CONFIGS, dict(self.key, content="blue"))
        eventually(lambda: self.metric("orbit_outage_copy_configs") >= 1, "没有建立副本")
        time.sleep(3.5)
        self.link.switch("hung")
        with ThreadPoolExecutor(16) as pool:
            results = list(pool.map(lambda _: read(self.node, self.key, READER), range(16)))
        self.assertEqual({status for status, *_ in results}, {200})
        self.assertLess(max(elapsed for *_, elapsed in results), 8)

    def test_reads_survive_connections_closed_halfway(self):
        """读取进行中连接断开，回滚也会失败。响应仍须来自副本，不能报告内部错误。"""
        self.node.call("PUT", CONFIGS, dict(self.key, content="blue"))
        eventually(lambda: self.metric("orbit_outage_copy_configs") >= 1, "没有建立副本")
        time.sleep(3.5)
        failed, stop = [], threading.Event()

        def work(_):
            while not stop.is_set():
                status, body, *_ = read(self.node, self.key, READER)
                if status != 200:
                    failed.append((status, body))

        with ThreadPoolExecutor(16) as pool:
            running = [pool.submit(work, index) for index in range(16)]
            try:
                for _ in range(8):
                    time.sleep(0.5)
                    self.link.switch("down")
                    time.sleep(0.2)
                    self.link.switch("up")
                    eventually(lambda: read(self.node, self.key, READER)[2] is None, "恢复后仍在使用副本", timeout=20)
            finally:
                stop.set()
            for item in running:
                item.result()
        self.assertEqual(failed, [])

    def test_other_node_with_database_answers_first(self):
        """关闭该功能时保持原来的行为。只有一个节点断开时，另一个节点仍返回当前值。"""
        self.node.call("PUT", CONFIGS, dict(self.key, content="blue"))
        plain = Node(self.data.name, self.cluster, "outage-b")
        self.addCleanup(plain.stop)
        plain.start(**self.settings, Orbit__OutageReadMinutes="0")
        time.sleep(4)
        self.link.switch("down")
        self.assertEqual(read(self.node, self.key, READER)[0], 200)
        self.assertEqual(read(plain, self.key, READER)[0], 503)
        # 副本只在期限内有效，进程重启后需要重新建立。
        self.assertEqual(self.probe("/health/read"), 200)

    def instance(self, service, port):
        return dict(namespaceId=self.ns, service=service, ip="127.0.0.1", port=port)

    def ports(self, node, healthy=True):
        """返回健康的或全部实例端口。数据库尚未恢复时返回空值。"""
        query = dict(namespaceId=self.ns, service="orders", availableOnly=str(healthy).lower())
        if node.call("GET", DISCOVERY, query, status=None) != 200:
            return None
        return [item["port"] for item in node.get(DISCOVERY, query)["items"]]

    def test_leases_pause_while_nobody_can_renew(self):
        """中断超过租约时间，恢复后的第一次查询仍返回中断前健康的实例，之后照常过期。早已失联的实例不会因此复活。"""
        for state in ("down", "hung"):
            with self.subTest(state=state):
                self.node.call("POST", INSTANCES, self.instance("orders", 8001), status=201)
                time.sleep(3)
                self.node.call("POST", INSTANCES, self.instance("orders", 8002), status=201)
                self.assertEqual(self.ports(self.node), [8002])
                self.link.switch(state)
                time.sleep(6)
                self.link.switch("up")
                eventually(lambda: self.ports(self.node) is not None, "数据库没有恢复", timeout=20)
                self.assertEqual(self.ports(self.node), [8002])
                self.node.call("POST", HEARTBEAT, self.instance("orders", 8001), status=404)
                eventually(lambda: self.ports(self.node) == [], "恢复后没有继续计时", timeout=6)
                eventually(lambda: not self.node.get(DISCOVERY, dict(namespaceId=self.ns, service="orders"))["items"], "没有过期", timeout=6)

    def test_leases_pause_when_the_clock_query_stalls(self):
        """数据库恰好在返回当前时间之前失去响应。这次查询恢复后得到的是新时间，仍不能把健康的实例当作过期。"""
        provider = os.environ["ORBIT_TEST_PROVIDER"].lower()
        clock = dict(postgresql=b"clock_timestamp()", mysql=b"UNIX_TIMESTAMP(CURRENT_TIMESTAMP(3))").get(provider)
        if not clock:
            self.skipTest("SQL Server 的查询内容经过加密，无法定位")
        if provider == "mysql":
            self.node.stop()
            connection = re.sub(r"SSL Mode=\w+", "", self.settings["Orbit__ConnectionString"])
            self.settings["Orbit__ConnectionString"] = connection.rstrip(";") + ";SSL Mode=None;AllowPublicKeyRetrieval=True"
            self.node.start(url=self.node.base, **self.settings)
        query = dict(namespaceId=self.ns, service="orders", availableOnly="true")
        seen, stop = [], threading.Event()

        def discover():
            while not stop.is_set():
                seen.append([item["port"] for item in self.node.get(DISCOVERY, query)["items"]])

        self.node.call("POST", INSTANCES, self.instance("orders", 8005), status=201)
        readers = [threading.Thread(target=discover, daemon=True) for _ in range(4)]
        for reader in readers:
            reader.start()
        # 持续查询的数量远多于后台任务，中断基本都落在查询实例的请求上。
        self.link.freeze_on = clock
        eventually(lambda: self.link.state == "hung", "没有等到读取时间的查询")
        time.sleep(6)
        # 只检查恢复前发出的请求，之后租约会照常过期。
        stop.set()
        self.link.switch("up")
        for reader in readers:
            reader.join(10)
        self.assertEqual(self.ports(self.node), [8005])
        self.assertEqual([ports for ports in seen if ports != [8005]], [])

    def test_leases_continue_while_another_node_works(self):
        """只有一个节点连不上数据库时，应用可以改用其他节点，租约照常到期。"""
        peer = Node(self.data.name, self.cluster, "outage-c")
        self.addCleanup(peer.stop)
        peer.start()
        self.node.call("POST", INSTANCES, self.instance("orders", 8003), status=201)
        self.link.switch("down")
        eventually(lambda: self.ports(peer) == [], "租约没有到期", timeout=6)
        self.link.switch("up")
        eventually(lambda: self.ports(self.node) is not None, "数据库没有恢复", timeout=20)
        self.assertEqual(self.ports(self.node), [])

    def test_leases_survive_a_crash_of_the_only_node(self):
        """唯一的节点崩溃后重新启动，停机期间不计入租约。"""
        self.node.call("POST", INSTANCES, self.instance("orders", 8004), status=201)
        time.sleep(0.7)
        self.node.stop(crash=True)
        time.sleep(5)
        self.node.start(url=self.node.base, **self.settings)
        # 用例不发送心跳。机器繁忙时从恢复到查询可能超过健康时限，因此只核对实例没有被删除。
        self.assertEqual(self.ports(self.node, healthy=False), [8004])


if __name__ == "__main__":
    unittest.main()
