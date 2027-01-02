"""用真实节点和本机健康端点验证退役、审计游标、跟踪、主动检查和告警。"""
from concurrent.futures import ThreadPoolExecutor
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
import secrets
import socket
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

    def probe(self, *targets):
        """把探活目标写入配置并启动节点，再登记对应的持久实例。"""
        settings = dict(IntervalMs=500, TimeoutMs=400, Failures=2, Successes=2)
        self.node.start(**{f"Orbit__HealthChecks__{index}__{name}": str(value)
                           for index, target in enumerate(targets) for name, value in dict(settings, **target).items()})
        for target in targets:
            self.node.call("POST", INSTANCES, dict(self.address(target), ephemeral=False), status=201)

    @staticmethod
    def address(target):
        return {name: target[name] for name in ("service", "ip", "port", "zone") if name in target}

    def problems(self):
        """返回各告警最后一段的原因，按可区分的服务名排列。"""
        return sorted(item["message"].split(" · ", 1)[1] for item in self.node.get(API + "/alerts")["items"])

    def test_tcp_probe(self):
        """没有 HTTP 健康端点的程序只检查端口。停止监听后不再提供给调用方，恢复后自动加入。"""
        listener = socket.create_server(("127.0.0.1", 0))
        target = dict(service="redis", ip="127.0.0.1", port=listener.getsockname()[1], Scheme="tcp")
        self.probe(target)
        healthy = lambda: self.node.get(INSTANCES, self.address(target))["healthy"]
        eventually(lambda: scrape(self.node)["orbit_probe_success_total"] >= 2, "没有探测", timeout=15)
        self.assertEqual((healthy(), self.problems()), (True, []))
        listener.close()
        eventually(lambda: not healthy(), "端口关闭后仍为健康", timeout=15)
        eventually(lambda: self.problems() == [f"redis 127.0.0.1:{target['port']} · 无法连接"], "告警没有说明原因")
        with socket.create_server(("127.0.0.1", target["port"])):
            eventually(healthy, "恢复监听后仍不健康", timeout=15)
            eventually(lambda: self.problems() == [], "恢复后告警仍存在")

    @unittest.skipUnless(os.environ.get("ORBIT_TEST_PROVIDER", "").lower() == "mysql", "需要 MySQL")
    def test_mysql_probe(self):
        """登录并执行查询，区分密码错误、查询表示未就绪和正常。告警不含密码和账号。"""
        fields = {name.strip().lower(): value.strip() for name, _, value in
                  (part.partition("=") for part in os.environ["ORBIT_TEST_CONNECTION_STRING"].split(";")) if value}
        password = next(fields[name] for name in ("password", "pwd") if name in fields)
        base = dict(ip=socket.gethostbyname(fields.get("server") or fields["host"]), port=int(fields.get("port", 3306)), Scheme="mysql",
                    Username=next(fields[name] for name in ("user id", "uid", "username", "user") if name in fields), Password=password,
                    IntervalMs=1000, TimeoutMs=1000)
        writable = dict(base, service="db-writable", Query="SELECT @@global.read_only = 0")
        denied = dict(base, service="db-denied", Password="wrong-" + password)
        standby = dict(base, service="db-standby", Query="SELECT @@global.read_only")
        empty = dict(base, service="db-empty", Query="SELECT 1 FROM DUAL WHERE 1 = 0", Database=fields["database"])
        self.probe(writable, denied, standby, empty)
        where = f"{base['ip']}:{base['port']}"
        expected = [f"db-denied {where} · MySQL 1045", f"db-empty {where} · 查询结果表示未就绪", f"db-standby {where} · 查询结果表示未就绪"]
        eventually(lambda: self.problems() == expected, "没有报告预期的问题", timeout=20)
        self.assertEqual([self.node.get(INSTANCES, self.address(target))["healthy"] for target in (writable, denied, standby, empty)],
                         [True, False, False, False])

    def test_probe_settings_are_checked_at_startup(self):
        """协议写错，或写了对当前协议没有作用的设置时不能启动，避免一直检查错误的内容。"""
        target = dict(service="redis", ip="127.0.0.1", port=6379)
        for extra in (dict(Scheme="redis"), dict(Scheme="tcp", Path="/health"), dict(Scheme="mysql"), dict(Scheme="http", Password="secret")):
            with self.subTest(**extra), self.assertRaises(RuntimeError):
                self.node.start(**{"Orbit__HealthChecks__0__" + name: str(value) for name, value in dict(target, **extra).items()})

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
