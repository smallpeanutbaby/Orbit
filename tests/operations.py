"""用真实节点和本机健康端点验证退役、审计游标、跟踪、主动检查和告警。"""
from concurrent.futures import ThreadPoolExecutor
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import secrets
import tempfile
import threading
import unittest
from urllib.error import HTTPError
from urllib.request import Request, ProxyHandler, build_opener

from cluster import ADMIN, READER, RUN, Node, eventually
from load import scrape
from orbit_http import API, CONFIGS, INSTANCES, WATCH


class HealthEndpoint(BaseHTTPRequestHandler):
    """测试自身控制的单一健康地址，初始返回故障。"""
    status = 503

    def do_GET(self):
        self.send_response(self.status if self.path == "/ready" else 404)
        self.end_headers()

    def log_message(self, *args):
        pass


class Operations(unittest.TestCase):
    def setUp(self):
        data = tempfile.TemporaryDirectory()
        self.addCleanup(data.cleanup)
        # Windows 终止进程时无法保证执行退出钩子，不能在下一用例中提前复用同一集群的活跃租约。
        self.node = Node(data.name, "op-" + secrets.token_hex(8), "operations")
        self.addCleanup(self.node.stop)

    def stream(self, node, path):
        request = Request(node.base + API + path, headers={"Authorization": "Bearer " + ADMIN})
        response = build_opener(ProxyHandler({})).open(request, timeout=10)
        self.addCleanup(response.close)
        response.readline()
        return response

    def reopened(self, node):
        try:
            self.stream(node, "/services/stream?service=billing").close()
            return True
        except HTTPError:
            return False

    def limited(self, node, path):
        """重复请求直到被拒绝，返回错误内容。"""
        for _ in range(50):
            try:
                build_opener(ProxyHandler({})).open(Request(node.base + path, headers={"Authorization": "Bearer " + ADMIN}), timeout=10).close()
            except HTTPError as error:
                self.assertEqual(error.code, 429)
                self.assertGreaterEqual(int(error.headers["Retry-After"]), 1)
                return json.load(error)
        self.fail("没有被限流")

    def test_compact_overview_preserves_scope_without_resource_arrays(self):
        """完整和精简概览使用同一身份。精简模式不返回实例、配置或审计，非管理员也不返回节点。"""
        n = self.node
        n.start()
        ns = dict(namespaceId="scope-" + RUN)
        n.call("PUT", CONFIGS, dict(ns, key="test", content="value"))
        n.call("POST", INSTANCES, dict(ns, service="billing", ip="127.0.0.1", port=9100, ephemeral=False), status=201)
        path = API + "/overview"
        full = n.get(path, ns)
        small = n.get(path, dict(ns, compact="true"))
        for key in ("username", "role", "grants", "namespaceId", "namespaces", "clusterId", "nodeId"):
            self.assertEqual(full[key], small[key])
        self.assertTrue(small["nodes"])
        for key in ("configs", "instances", "events"):
            self.assertTrue(full[key])
            self.assertEqual(small[key], [])
        self.assertEqual(n.get(path, dict(ns, compact="true"), token=READER)["nodes"], [])
        n.get(path, dict(ns, compact="1"), status=400)

    def test_traffic_limits(self):
        """超出上限的请求返回 429，续约、注销和登录不受影响。只统计时照常处理。"""
        n = self.node
        # 较慢的机器上，前面的读取可能超过测试节点的租期。租期记录在数据库中，两次启动必须相同。
        lease = dict(Orbit__UnhealthyAfterMs="60000", Orbit__ExpireAfterMs="120000")
        n.start(Orbit__Limits__Mode="Enforce", Orbit__Limits__ReadsPerSecond="1", Orbit__Limits__RegistrationsPerSecond="2",
                Orbit__Limits__ManagementPerSecond="200", Orbit__Limits__ConnectionsPerIp="2", **lease)
        host = dict(service="billing", ip="10.0.0.1", port=9100)
        n.call("POST", INSTANCES, host, status=201)

        def statuses(count, method, path, values):
            with ThreadPoolExecutor(8) as pool:
                return list(pool.map(lambda _: n.call(method, path, values, status=None), range(count)))

        # 执行期间会恢复少量额度，只核对大部分请求被拒绝。上限设为 1，较慢的机器上也成立。
        reads = statuses(60, "GET", API + "/services/instances", dict(service="billing"))
        self.assertGreaterEqual(reads.count(200), 1)
        self.assertGreater(reads.count(429), 30)
        self.assertEqual(set(reads), {200, 429})
        self.assertEqual(set(statuses(30, "POST", INSTANCES + "/heartbeat", host)), {200})
        statuses(20, "PATCH", INSTANCES, dict(host, weight=2))
        n.call("DELETE", INSTANCES, host, status=204)
        error = self.limited(n, API + "/services/instances?service=billing")
        self.assertEqual(error["code"], "rate_limited")

        streams = [self.stream(n, "/services/stream?service=billing") for _ in range(2)]
        self.assertEqual(self.limited(n, API + "/services/stream?service=billing")["code"], "rate_limited")
        n.call("POST", WATCH, dict(items=[dict(key="a", revision=0)], timeoutMs=1000), status=429)
        streams.pop().close()
        eventually(lambda: self.reopened(n), "断开后名额没有释放")
        for stream in streams:
            stream.close()
        rows = scrape(n)
        self.assertGreater(rows['orbit_limited_total{kind="reads",action="rejected"}'], 30)
        self.assertGreater(rows['orbit_limited_total{kind="ip_connections",action="rejected"}'], 1)
        self.assertEqual(rows['orbit_limited_total{kind="reads",action="observed"}'], 0)

        n.stop()
        n.start(Orbit__Limits__Mode="Observe", Orbit__Limits__ReadsPerSecond="1", **lease)
        self.assertEqual(set(statuses(60, "GET", API + "/services/instances", dict(service="billing"))), {200})
        self.assertGreater(scrape(n)['orbit_limited_total{kind="reads",action="observed"}'], 30)

    def test_cross_cluster_policy_is_not_inherited_from_entry(self):
        """即使是共库管理员，也不能借由另一集群的直发入口跳过目标审批。"""
        self.node.start()
        controlled = Node(self.node.data, "approval-" + RUN, "controlled")
        self.addCleanup(controlled.stop)
        controlled.start(Orbit__RequireApproval="true")
        self.node.call("PUT", CONFIGS, dict(key="protected", content="draft"),
                       headers={"X-Orbit-Cluster": controlled.cluster}, status=409, code="cluster_mismatch")
        controlled.get(CONFIGS, dict(key="protected"), status=404)

    def test_probe_alert_and_recovery(self):
        HealthEndpoint.status = 503
        server = ThreadingHTTPServer(("127.0.0.1", 0), HealthEndpoint)
        self.addCleanup(server.server_close)
        threading.Thread(target=server.serve_forever, daemon=True).start()
        self.addCleanup(server.shutdown)
        address = dict(service="billing", ip="127.0.0.1", port=server.server_port)
        config = dict(address, IntervalMs=500, TimeoutMs=400, Failures=2, Successes=2, Path="/ready")
        self.node.start(**{"Orbit__HealthChecks__0__" + k: str(v) for k, v in config.items()})
        self.node.call("POST", INSTANCES, dict(address, ephemeral=False), status=201)
        alerts = API + "/alerts"
        self.node.get(alerts, token=READER, status=403)
        eventually(lambda: bool(self.node.get(alerts)["items"]), "探活未告警", timeout=15)
        self.assertFalse(self.node.get(INSTANCES, address)["healthy"])
        HealthEndpoint.status = 200
        eventually(lambda: not self.node.get(alerts)["items"], "恢复后告警仍存在", timeout=15)
        self.assertTrue(self.node.get(INSTANCES, address)["healthy"])
        changes = [row["action"] for row in self.node.get(API + "/audit")["items"] if row["actor"] == "system:health"]
        self.assertEqual(changes, ["instance.recovered", "instance.unhealthy"])

    def test_cursor_retirement_and_telemetry(self):
        n = self.node
        n.start()
        other = Node(n.data, n.cluster, "retired")
        self.addCleanup(other.stop)
        other.start()
        path, target = API + "/nodes", {"nodeId": other.name}
        n.call("DELETE", path, target, token=READER, status=403)
        n.call("DELETE", path, target, status=409, code="node_online")
        other.stop()
        # 已主动离群时立即通过。若进程直接退出，先等待数据库判定租约超时，避免重复删除改变冲突计数。
        eventually(lambda: not any(row["nodeId"] == other.name and row["online"]
                                   for row in n.get(API + "/overview")["nodes"]), "等待离线节点超时")
        n.call("DELETE", path, target, status=204)
        n.call("DELETE", path, target, status=404, code="node_not_found")
        for i in range(4):
            n.call("PUT", CONFIGS, dict(key="count", content=str(i)))
        first = n.get(API + "/audit", dict(pageSize=2))
        self.assertEqual(len(first["items"]), 2)
        n.call("PUT", CONFIGS, dict(key="count", content="new"))
        second = n.get(API + "/audit", dict(before=first["nextBefore"]))
        self.assertIsNone(second["nextBefore"])
        self.assertEqual(len(second["items"]), 3)
        self.assertEqual(second["items"][-1]["action"], "node.retire")
        self.assertLess(second["items"][0]["id"], first["items"][-1]["id"])
        n.get(API + "/audit", token=READER, status=403)
        n.get("/metrics", token=READER, status=403)
        n.call("POST", WATCH, dict(items=[dict(key="count")], timeoutMs=0))
        trace = "74a3654adaab42b98a14b8d6c8dae056"
        req = Request(n.base + "/metrics", headers={"Authorization": "Bearer " + ADMIN,
                                                   "traceparent": f"00-{trace}-d33e01deca523eda-01"})
        with build_opener(ProxyHandler({})).open(req, timeout=5) as response:
            self.assertEqual(response.headers["X-Trace-Id"], trace)
            text = response.read().decode()
            self.assertIn("orbit_watch_seconds_count 1\n", text)
            self.assertIn("orbit_conflicts_total 1\n", text)
            self.assertIn("orbit_database_seconds_bucket", text)
            self.assertNotIn(ADMIN, text)


if __name__ == "__main__":
    unittest.main(verbosity=2)
