"""构建 Release 后运行 python3 tests/cluster.py。

启动三个真实进程。默认共享临时 SQLite 文件；若显式设置 ORBIT_TEST_PROVIDER 和 ORBIT_TEST_CONNECTION_STRING，
请仅指向测试数据库。每次随机生成节点和业务键，外部库会保留测试记录。
"""

from concurrent.futures import ThreadPoolExecutor, TimeoutError
import hashlib
from http.cookiejar import CookieJar
import json
import os
from pathlib import Path
import secrets
import socket
import subprocess
import tempfile
import threading
import time
import unittest
from urllib.error import HTTPError, URLError
from urllib.parse import urlencode, unquote_plus
from urllib.request import build_opener, HTTPCookieProcessor, ProxyHandler, Request


PROJECT = Path(__file__).resolve().parents[1] / "src" / "Orbit"
DLL = PROJECT / "bin" / "Release" / "net10.0" / "Orbit.dll"
INSTANCE = "/nacos/v1/ns/instance"
CONFIG = "/nacos/v1/cs/configs"
NAMESPACES = "/api/namespaces"
OVERVIEW = "/api/overview"
ADMIN, WRITER, READER = (secrets.token_hex(24) for _ in range(3))
RUN = secrets.token_hex(6)


class Node:
    def __init__(self, data, cluster, name):
        self.cluster = cluster
        self.name = f"{name}-{RUN}"
        self.data = data
        self.proc = None

    def start(self):
        with socket.socket() as sock:
            sock.bind(("127.0.0.1", 0))
            self.base = f"http://127.0.0.1:{sock.getsockname()[1]}"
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
        self.proc = subprocess.Popen([os.environ.get("DOTNET", "dotnet"), str(DLL)],
                                     cwd=PROJECT, env=env, stdout=subprocess.DEVNULL)
        deadline = time.monotonic() + 25
        while self.proc.poll() is None and time.monotonic() < deadline:
            try:
                self.call("GET", "/health", token=None)
                return
            except (URLError, OSError):
                time.sleep(0.08)
        self.stop()
        raise RuntimeError(f"{self.name} 未就绪，检查 Release 构建和测试数据库")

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

    def call(self, method, path, values=None, *, token=ADMIN, cookies=None,
             headers=None, status=200):
        url, body = self.base + path, None
        if method in ("GET", "DELETE"):
            if values:
                url += "?" + urlencode(values)
        else:
            body = urlencode(values or {}).encode()
        fields = dict(headers or {})
        handlers = [ProxyHandler({})]
        if cookies is not None:
            handlers.append(HTTPCookieProcessor(cookies))
            fields["X-Orbit"] = "console"
        elif token is not None:
            fields["Authorization"] = f"Bearer {token}"
        req = Request(url, method=method, data=body, headers=fields)
        try:
            response = build_opener(*handlers).open(req, timeout=10)
        except HTTPError as error:
            response = error
        with response:
            text = response.read().decode()
            if status is None:
                return response.status
            if response.status != status:
                raise AssertionError(f"{self.name} {method} {path} 预期 {status}，"
                                     f"收到 {response.status} {text[:300]}")
            return text

    def get(self, path, values=None, **options):
        return json.loads(self.call("GET", path, values, **options))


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

    def test_provider_and_authority(self):
        requested = os.environ.get("ORBIT_TEST_PROVIDER", "SQLite")
        current = self.a.get(OVERVIEW)
        self.assertEqual(current["provider"].lower(), requested.lower())
        self.a.call("GET", OVERVIEW, token=READER, headers={"X-Orbit-Cluster": "beta"}, status=403)
        self.a.call("GET", OVERVIEW, headers={"X-Orbit-Cluster": "missing-" + RUN}, status=404)
        self.a.call("GET", OVERVIEW, token="incorrect", status=401)
        self.assertEqual({row["clusterId"] for row in self.a.get("/api/clusters", token=WRITER)}, {"alpha"})

    def test_auth_and_namespaces(self):
        browser = CookieJar()
        self.a.call("GET", OVERVIEW, cookies=browser, status=401)
        self.a.call("POST", "/api/login", dict(username="admin", password=ADMIN),
                    cookies=browser)
        self.assertTrue(any(cookie.has_nonstandard_attr("httponly") or
                            cookie.has_nonstandard_attr("HttpOnly") for cookie in browser))
        ns = dict(namespaceId="team-" + RUN)
        for token in (READER, WRITER):
            self.a.call("POST", NAMESPACES, ns, token=token, status=403)
        self.a.call("POST", NAMESPACES, dict(ns, description="共享配置测试"), cookies=browser)
        self.assertIn(ns["namespaceId"], self.peer.get(OVERVIEW)["namespaces"])
        self.assertNotIn(ns["namespaceId"], self.b.get(OVERVIEW)["namespaces"])

        cfg = dict(tenant=ns["namespaceId"], dataId="roles", group="test")
        host = dict(ns, serviceName="orders", ip="127.0.0.1", port=9001)
        self.a.call("POST", CONFIG, dict(cfg, content="v1"), token=WRITER)
        self.a.call("POST", INSTANCE, dict(host, ephemeral="false"), token=WRITER)
        self.peer.call("POST", CONFIG, dict(cfg, content="v2"), token=READER, status=403)
        self.peer.call("DELETE", INSTANCE, host, token=READER, status=403)
        self.assertEqual(self.peer.call("GET", CONFIG, cfg, token=READER), "v1")
        self.assertEqual(self.peer.get(INSTANCE, host, token=READER)["port"], 9001)
        events = self.peer.get(OVERVIEW, ns)["events"]
        self.assertTrue({"config.publish", "instance.register"} <=
                        {event["action"] for event in events})
        self.a.call("DELETE", NAMESPACES, ns, status=409)
        self.peer.call("DELETE", CONFIG, cfg, token=WRITER)
        self.a.call("DELETE", NAMESPACES, ns, status=409)
        self.peer.call("DELETE", INSTANCE, host, token=WRITER)
        self.a.call("DELETE", NAMESPACES, ns, cookies=browser)
        self.assertNotIn(ns["namespaceId"], self.peer.get(OVERVIEW)["namespaces"])
        self.a.call("POST", "/api/logout", cookies=browser)
        self.a.call("GET", OVERVIEW, cookies=browser, status=401)

    def test_cross_node_registry(self):
        service = dict(serviceName="catalog-" + RUN, groupName="retail")
        host = dict(service, ip="127.0.0.1", port=9100, clusterName="east")
        for port, area, enabled in ((9101, "east", "false"), (9102, "west", "true")):
            self.a.call("POST", INSTANCE, dict(host, port=port, clusterName=area,
                                               enabled=enabled, ephemeral="false"))

        def ports(node, **options):
            rows = node.get(INSTANCE + "/list", dict(service, **options))["hosts"]
            return sorted(row["port"] for row in rows)

        self.a.call("POST", INSTANCE, dict(host, ephemeral="true"))
        self.assertEqual(ports(self.peer), [9100, 9101, 9102])
        self.assertEqual(ports(self.b), [])
        self.assertEqual(ports(self.peer, clusters="east", healthyOnly="true"), [9100])
        self.assertEqual(ports(self.peer, clusters="west", healthyOnly="true"), [9102])
        eventually(lambda: ports(self.peer, healthyOnly="true") == [9102],
                   "节点未根据租约过滤失去心跳的实例")
        self.assertFalse(self.a.get(INSTANCE, host)["healthy"])
        beat = self.peer.call("PUT", INSTANCE + "/beat", host, token=WRITER)
        self.assertEqual(json.loads(beat)["code"], 10200)
        self.assertEqual(ports(self.a, clusters="east,west", healthyOnly="true"), [9100, 9102])
        self.peer.call("DELETE", INSTANCE, host)
        self.assertEqual(ports(self.a), [9101, 9102])

    def test_config_watch_and_cluster_isolation(self):
        key = dict(dataId="palette-" + RUN, group="shop")
        self.a.call("POST", CONFIG, dict(key, content="blue"))
        self.b.call("GET", CONFIG, key, status=404)
        self.b.call("POST", CONFIG, dict(key, content="green"))
        self.assertEqual(self.peer.call("GET", CONFIG, key), "blue")
        select_beta = {"X-Orbit-Cluster": "beta"}
        self.assertEqual(self.a.call("GET", CONFIG, key, headers=select_beta), "green")
        self.assertEqual(self.a.get(OVERVIEW, headers=select_beta)["clusterId"], "beta")

        # 监听方和发布方位于两个进程。MD5 是 v1 协议约定的内容标记。
        prefix = key["dataId"] + "\x02shop"
        digest = hashlib.md5(b"blue").hexdigest()
        probe = {"Listening-Configs": prefix + "\x02" + digest + "\x01"}
        with ThreadPoolExecutor(max_workers=1) as pool:
            listener = pool.submit(self.peer.call, "POST", CONFIG + "/listener", probe,
                                   token=READER, headers={"Long-Pulling-Timeout": "7000"})
            with self.assertRaises(TimeoutError):
                listener.result(timeout=0.25)
            self.b.call("POST", CONFIG, dict(key, content="amber"))
            with self.assertRaises(TimeoutError):
                listener.result(timeout=0.35)
            self.a.call("POST", CONFIG, dict(key, content="red"))
            self.assertEqual(unquote_plus(listener.result(timeout=4)), prefix + "\x01")
        self.assertEqual(self.peer.call("GET", CONFIG, key), "red")
        self.assertEqual(self.b.call("GET", CONFIG, key), "amber")

    def test_concurrent_writers(self):
        key = dict(dataId="race-" + RUN, group="test")
        self.a.call("POST", CONFIG, dict(key, content="initial", expectedRevision=0))
        revision = self.peer.get("/api/history", key)[0]["revision"]
        barrier = threading.Barrier(2, timeout=5)

        def edit(node):
            barrier.wait()
            changes = dict(key, content=node.name, expectedRevision=revision)
            return node.call("POST", CONFIG, changes, token=WRITER, status=None)

        with ThreadPoolExecutor(max_workers=2) as pool:
            codes = list(pool.map(edit, (self.a, self.peer)))
        self.assertEqual(sorted(codes), [200, 409])
        winner = (self.a, self.peer)[codes.index(200)].name
        for node in (self.a, self.peer):
            self.assertEqual(node.call("GET", CONFIG, key), winner)
            history = node.get("/api/history", key)
            self.assertEqual([item["content"] for item in history], [winner, "initial"])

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
        clusters = {c["clusterId"]: c for c in self.a.get("/api/clusters")}
        for name, minimum in (("alpha", 2), ("beta", 1)):
            self.assertGreaterEqual(clusters[name]["onlineNodes"], minimum)
            self.assertGreaterEqual(clusters[name]["totalNodes"], clusters[name]["onlineNodes"])

        key = dict(dataId="durable-" + RUN, group="test")
        host = dict(serviceName="durable-" + RUN, ip="127.0.0.1", port=9200)
        self.peer.call("POST", CONFIG, dict(key, content="saved"))
        self.peer.call("POST", INSTANCE, dict(host, ephemeral="false"))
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
        self.assertEqual(self.a.call("GET", CONFIG, key), "saved")
        self.assertFalse(self.peer.get(INSTANCE, host)["ephemeral"])


if __name__ == "__main__":
    unittest.main(verbosity=2)
