"""构建 Release 后运行 python3 tests/gateways.py。两个网关均使用临时 SQLite 和真实的回环 HTTP 服务。"""
from collections import Counter
from contextlib import closing
from http.client import HTTPConnection, HTTPException
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import os
from pathlib import Path
import socket
import subprocess
import tempfile
import threading
import time
import unittest

from cluster import Node, READER, RUN, eventually
from orbit_http import API, DISCOVERY, HEARTBEAT, INSTANCES


EXAMPLES = Path(__file__).resolve().parents[1] / "examples"
PATH = "/orders/ping?foo=bar"


class Echo(BaseHTTPRequestHandler):
    """返回实际命中的端口和原始路径。只记录凭据是否外泄，断言失败也不打印令牌。"""

    def do_GET(self):
        if any(READER in value for value in self.headers.values()):
            self.server.leaked.set()
        self.server.visited.set()
        body = f"{self.server.server_port} {self.path}".encode()
        self.send_response(200)
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def log_message(self, *args):
        pass


class Gateways(unittest.TestCase):
    def backend(self):
        server = ThreadingHTTPServer(("127.0.0.1", 0), Echo)
        server.visited = threading.Event()
        server.leaked = threading.Event()
        worker = threading.Thread(target=server.serve_forever, args=(0.05,), daemon=True)
        worker.start()
        self.addCleanup(server.server_close)
        self.addCleanup(worker.join)
        self.addCleanup(server.shutdown)
        return server

    def start_gateway(self, name, registry, scope):
        directory = EXAMPLES / name / "bin" / "Release" / "net10.0"
        dll = directory / (name + ".dll")
        if not dll.is_file():
            self.fail(f"缺少 {dll.name}，请先执行 dotnet build Orbit.slnx -c Release")
        with socket.socket() as sock:
            sock.bind(("127.0.0.1", 0))
            self.port = sock.getsockname()[1]
        env = {k: v for k, v in os.environ.items()
               if not k.upper().startswith(("ORBIT_", "ASPNETCORE_", "KESTREL__"))}
        env.update(ASPNETCORE_URLS=f"http://127.0.0.1:{self.port}", ORBIT_URL=registry.base,
                   ORBIT_USERNAME="reader", ORBIT_PASSWORD=READER, ORBIT_CLUSTER_ID=registry.cluster, ORBIT_ZONES="east,west",
                   ORBIT_NAMESPACE=scope["namespaceId"], ORBIT_GROUP=scope["group"])
        self.gateway = subprocess.Popen([os.environ.get("DOTNET", "dotnet"), str(dll)],
                                        cwd=directory, env=env, stdout=subprocess.DEVNULL)
        self.addCleanup(self.stop_gateway)

    def stop_gateway(self):
        if self.gateway.poll() is None:
            self.gateway.terminate()
            try:
                self.gateway.wait(timeout=5)
            except subprocess.TimeoutExpired:
                self.gateway.kill()
                self.gateway.wait()

    def expect_route(self, backend=None, timeout=15):
        """启动和订阅推送是异步的。必须收到网关响应，连接失败不代表实例已摘除。"""
        deadline = time.monotonic() + timeout
        expected = self.empty_status if backend is None else 200
        last = None
        while time.monotonic() < deadline:
            self.assertIsNone(self.gateway.poll(), "网关进程意外退出")
            try:
                with closing(HTTPConnection("127.0.0.1", self.port, timeout=3)) as conn:
                    conn.request("GET", PATH)
                    reply = conn.getresponse()
                    body = reply.read()
                    last = reply.status
                    if last == expected and (backend is None or body == f"{backend.server_port} {PATH}".encode()):
                        return
            except (OSError, HTTPException) as error:
                last = type(error).__name__
            time.sleep(0.12)
        self.fail(f"网关未收敛至预期目标，期待 HTTP {expected} 和正确转发路径，最近结果 {last}")

    def hits(self, times):
        """统计各后端收到的请求数，每个请求都必须成功。"""
        ports = Counter()
        with closing(HTTPConnection("127.0.0.1", self.port, timeout=3)) as conn:
            for _ in range(times):
                conn.request("GET", PATH)
                reply = conn.getresponse()
                body = reply.read()
                self.assertEqual(reply.status, 200)
                ports[int(body.split()[0])] += 1
        return ports

    def expect_share(self, minor, major):
        eventually(lambda: self.hits(30)[major.server_port] > 20, "流量没有转向权重较高的实例")
        self.assertIn(self.hits(200)[minor.server_port], range(2, 61), "流量比例与 1:9 的权重不符")

    def expect_only(self, backend):
        eventually(lambda: set(self.hits(30)) == {backend.server_port}, "已注销的实例仍在接收流量")

    def exercise(self, name, empty_status):
        # 网关自行定义无可用后端的状态码。不能把任意错误响应都当作摘流成功。
        self.empty_status = empty_status
        work = tempfile.TemporaryDirectory()
        self.addCleanup(work.cleanup)
        registry = Node(work.name, "gateway-" + RUN, "registry")
        self.addCleanup(registry.stop)
        # 停机超过三个心跳间隔才算中断，此时租约会顺延。这里把间隔调长，使停机期间租约照常到期。
        settings = dict(Orbit__Provider="SQLite", Orbit__ConnectionString="", Orbit__NodeTimeoutMs="30000",
                        Orbit__NodeHeartbeatMs="9000")
        registry.start(**settings)
        first, second, excluded = self.backend(), self.backend(), self.backend()
        scope = dict(namespaceId="shop-" + RUN, group="retail", service="orders", ip="127.0.0.1")

        def register(backend, **fields):
            key = dict(scope, port=backend.server_port, zone="east")
            key.update(fields)
            registry.call("POST", INSTANCES, {"ephemeral": False, **key}, status=201)
            return key

        # 这些地址都能响应 HTTP。任何被错误纳入的后端即使仅命中一次，也会在末尾被检测到。
        register(excluded, namespaceId="public")
        register(excluded, group="DEFAULT_GROUP")
        register(excluded, service="payments")
        register(excluded, zone="north")
        register(excluded, healthy=False)
        self.start_gateway(name, registry, scope)
        self.expect_route(timeout=30)

        # 在网关不重启、旧后端仍存活的情况下检验注册、摘流、跨区替换、注销和恢复。
        a = register(first)
        self.expect_route(first)
        registry.call("PATCH", INSTANCES, dict(a, enabled=False))
        self.expect_route()
        b = register(second, zone="west")
        self.expect_route(second)
        registry.call("DELETE", INSTANCES, b, status=204)
        self.expect_route()
        registry.call("PATCH", INSTANCES, dict(a, enabled=True))
        self.expect_route(first)
        registry.call("PATCH", INSTANCES, dict(a, weight=0))
        self.expect_route()
        registry.call("PATCH", INSTANCES, dict(a, weight=1))
        self.expect_route(first)

        # 权重决定流量比例，在线调整后按新比例分配。200 次请求中少数方期望 20 次，标准差约 4。
        b = register(second, zone="west", weight=9)
        self.expect_share(first, second)
        registry.call("PATCH", INSTANCES, dict(a, weight=9))
        registry.call("PATCH", INSTANCES, dict(b, weight=1))
        self.expect_share(second, first)
        registry.call("DELETE", INSTANCES, b, status=204)
        self.expect_only(first)

        # 关闭实例的端口但保留注册，相当于进程崩溃后租约尚未到期。hits 要求每个请求都成功。
        crashed = self.backend()
        c = register(crashed, weight=9)
        eventually(lambda: self.hits(30)[crashed.server_port] > 5, "新实例没有接收流量")
        crashed.shutdown()
        crashed.server_close()
        self.assertEqual(self.hits(100), {first.server_port: 100}, "崩溃的实例影响了业务流量")
        registry.call("DELETE", INSTANCES, c, status=204)

        # 再加入一个权重相同的临时实例。最后一次续约后立即让注册中心崩溃，模拟停机期间租约到期。
        lease = register(second, zone="west", weight=9, ephemeral=True)
        del lease["ephemeral"], lease["weight"]

        def renewed():
            registry.call("POST", HEARTBEAT, lease)
            return self.hits(30)[second.server_port] > 0

        eventually(renewed, "临时实例没有接收流量")
        registry.call("POST", HEARTBEAT, lease)
        registry.stop(crash=True)
        both = {first.server_port, second.server_port}
        deadline = time.monotonic() + 5
        while time.monotonic() < deadline:
            self.assertEqual(set(self.hits(40)), both, "注册中心停机影响了业务流量")
            time.sleep(0.1)

        # 由新节点接替原地址，崩溃节点的标识在超时前不能复用。此时临时实例已从目录中消失。
        registry.name += "-next"
        registry.start(registry.base, **settings)
        listed = registry.get(DISCOVERY, {k: scope[k] for k in ("namespaceId", "group", "service")})["items"]
        self.assertIn(first.server_port, [row["port"] for row in listed])
        self.assertNotIn(second.server_port, [row["port"] for row in listed])

        # 网关重连后先保留尚未重新注册的实例。已重新出现的实例注销后立即摘除，其余在宽限期后摘除。
        # 订阅目录会暂时保留崩溃节点的旧记录，须确认连接已建立在新节点上。
        def resubscribed():
            rows = registry.get(API + "/subscriptions", dict(namespaceId=scope["namespaceId"]))["items"]
            return any(row["nodeId"] == registry.name for row in rows)

        eventually(resubscribed, "网关没有重新订阅", timeout=15)
        self.assertEqual(set(self.hits(40)), both, "重连后丢失了仍在运行的实例")
        # 订阅先登记，首份列表稍后才送达。网关按新权重转发，说明已收到含该实例的列表，此后注销才会立即生效。
        registry.call("PATCH", INSTANCES, dict(a, weight=1000))
        eventually(lambda: self.hits(30)[second.server_port] <= 3, "网关没有收到重连后的实例列表")
        registry.call("DELETE", INSTANCES, a, status=204)
        self.expect_only(second)
        # 宽限期默认为 30 秒，从网关重连后收到首份列表时算起。
        self.expect_route(timeout=40)
        self.assertFalse(excluded.visited.is_set(), "请求命中了作用域外或不健康的实例")
        for server in (first, second, excluded):
            self.assertFalse(server.leaked.is_set(), "网关向业务实例发送了注册中心令牌")

    def test_yarp(self):
        self.exercise("YarpGateway", empty_status=503)

    def test_ocelot(self):
        self.exercise("OcelotGateway", empty_status=404)


if __name__ == "__main__":
    unittest.main(verbosity=2)
