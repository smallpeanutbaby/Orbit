"""代表实例的连接断开后提前移除实例。默认使用 SQLite，设置 ORBIT_TEST_PROVIDER 和 ORBIT_TEST_CONNECTION_STRING 后使用外部数据库。

各语言 SDK 的重连由 tests/sdks.py 和 tests/hosting.py 检查，这里只检查服务端。
"""
import os
import secrets
import socket
import tempfile
import threading
import time
import unittest
from urllib.parse import urlsplit

from cluster import ADMIN, Node, READER, WRITER, eventually
from load import scrape
from orbit_http import API, DISCOVERY, HEARTBEAT, INSTANCES
from outage import Forwarder, through
from streams import Mirror, SERVICE, connect

CONNECTION = INSTANCES + "/connection"
GRACE = 1.0


class Link:
    """一条代表实例的连接。在后台持续读取，直到任意一方断开。"""

    def __init__(self, base, instance, registration):
        node = type("Target", (), dict(base=base))
        self.stream = connect(node, CONNECTION, dict(instance, registration=registration), WRITER)
        self.lines, self.ended = [], threading.Event()
        threading.Thread(target=self._read, daemon=True).start()
        eventually(lambda: self.lines, "没有收到心跳")

    def _read(self):
        try:
            for line in self.stream:
                self.lines.append(line.decode().strip())
        except (OSError, ValueError):
            pass
        self.ended.set()

    def cut(self):
        """进程被强制结束时，操作系统关闭它的全部连接。"""
        self.stream.fp.raw._sock.shutdown(socket.SHUT_RDWR)
        self.ended.wait(5)
        return time.monotonic()


class Connections(unittest.TestCase):
    def setUp(self):
        data = tempfile.TemporaryDirectory()
        self.addCleanup(data.cleanup)
        # 租约远长于用例，实例提前消失只能来自连接断开。
        self.settings = dict(Orbit__UnhealthyAfterMs="60000", Orbit__ExpireAfterMs="120000", Orbit__DisconnectGraceMs=str(int(GRACE * 1000)))
        cluster = "links-" + secrets.token_hex(6)
        self.nodes = [Node(data.name, cluster, name) for name in ("first", "second")]
        for node in self.nodes:
            self.addCleanup(node.stop)
            node.start(**self.settings)
        self.ns = "links-" + secrets.token_hex(4)
        self.scope = dict(namespaceId=self.ns, service="orders")

    def address(self, port):
        return dict(self.scope, ip="10.0.0.1", port=port)

    def register(self, port, **extra):
        """注册后返回服务端分配的代次。"""
        metadata = {"orbit.registration": secrets.token_hex(16)}
        host = self.nodes[1].call("POST", INSTANCES, dict(self.address(port), metadata=metadata, **extra), status=201)
        return host["metadata"]["orbit.registration"]

    def link(self, port, node=0, base=None, registration=None):
        return Link(base or self.nodes[node].base, self.address(port), registration or self.register(port))

    def ports(self):
        return sorted(item["port"] for item in self.nodes[1].get(DISCOVERY, self.scope)["items"])

    def removed(self):
        rows = self.nodes[1].get(API + "/audit", dict(namespaceId=self.ns, limit=100))["items"]
        return sorted(int(row["target"].rsplit(":", 1)[-1]) for row in rows
                      if (row["action"], row["actor"]) == ("instance.disconnect", "system:connection"))

    def test_removes_the_instance_soon_after_the_process_dies(self):
        """断开后稍等片刻就移除并通知订阅者。没有连接、断开后仍有心跳和已经重新连接的实例都保留。"""
        generations = {port: self.register(port) for port in (8001, 8002, 8003, 8004)}
        links = {port: self.link(port, registration=generations[port]) for port in (8001, 8002, 8003)}
        keep = [self.link(port) for port in (8005, 8006, 8007, 8008)]
        mirror = Mirror(connect(self.nodes[1], SERVICE, self.scope))
        mirror.follow(lambda items: len(items) == 8)
        self.assertEqual(scrape(self.nodes[0])["orbit_instance_connections"], 7)

        started = links[8001].cut()
        mirror.follow(lambda items: 8001 not in {port for _, _, port in items})
        elapsed = time.monotonic() - started
        print(f"进程退出 {elapsed:.1f} 秒后订阅者收到通知", flush=True)
        self.assertGreater(elapsed, GRACE * 0.9)
        self.assertLess(elapsed, GRACE + 2.5)
        self.assertEqual(self.removed(), [8001])
        self.assertEqual(scrape(self.nodes[0])["orbit_instance_disconnects_total"], 1)

        links[8002].cut()
        time.sleep(GRACE / 3)
        self.nodes[1].call("POST", HEARTBEAT, self.address(8002))
        links[8003].cut()
        again = self.link(8003, node=1, registration=generations[8003])
        time.sleep(GRACE + 1)
        self.assertEqual(self.ports(), list(range(8002, 8009)))

        # 换用新的连接后，旧连接断开不影响实例。重新注册后，之前的代次不能再使用。
        newer = self.link(8003, registration=generations[8003])
        again.cut()
        time.sleep(GRACE + 1)
        self.assertEqual((self.ports(), self.removed()), (list(range(8002, 8009)), [8001]))
        self.nodes[0].call("DELETE", INSTANCES, self.address(8003), status=204)
        self.register(8003)
        newer.cut()
        time.sleep(GRACE + 1)
        self.assertIn(8003, self.ports())
        self.nodes[0].get(CONNECTION, dict(self.address(8003), registration=generations[8003]), token=WRITER, status=409, code="instance_changed")
        self.assertFalse(any(link.ended.is_set() for link in keep))

    def test_accepts_only_the_registered_process(self):
        generation = self.register(8001)
        self.nodes[1].call("POST", INSTANCES, dict(self.address(8002), ephemeral=False), status=201)

        def refuse(port, status, code, token=WRITER, **extra):
            self.nodes[0].get(CONNECTION, dict(self.address(port), **extra), token=token, status=status, code=code)

        refuse(8001, 403, "permission_denied", token=READER, registration=generation)
        refuse(8001, 409, "instance_changed", registration=secrets.token_hex(16))
        refuse(8002, 409, "instance_changed", registration=generation)
        refuse(8009, 404, "instance_not_found", registration=generation)
        refuse(8001, 400, "invalid_request")
        self.assertEqual(scrape(self.nodes[0])["orbit_instance_connections"], 0)

    def test_keeps_instances_when_the_network_fails(self):
        """负载均衡重启时大量连接同时断开，实例全部保留。之后单个进程退出仍能立即移除。"""
        target = urlsplit(self.nodes[0].base)
        balancer = Forwarder((target.hostname, target.port))
        self.addCleanup(balancer.close)
        generations = {port: self.register(port) for port in range(8001, 8009)}

        def open_all():
            return {port: self.link(port, base=f"http://127.0.0.1:{balancer.port}", registration=value) for port, value in generations.items()}

        links = open_all()
        balancer.switch("down")
        for link in links.values():
            self.assertTrue(link.ended.wait(5))
        time.sleep(GRACE + 1)
        self.assertEqual((self.ports(), self.removed()), (sorted(generations), []))

        balancer.switch("up")
        links = open_all()
        time.sleep(GRACE * 2)
        links.pop(8004).cut()
        eventually(lambda: self.removed() == [8004], "恢复后没有移除退出的进程", GRACE + 3)
        self.assertEqual(self.ports(), sorted(set(generations) - {8004}))

    def test_keeps_instances_when_a_node_goes_away(self):
        """节点崩溃、正常停止和迁出连接都不代表应用退出。"""
        first = self.nodes[0]
        generation = self.register(8001)
        for action in ("drain", "crash", "stop"):
            link = self.link(8001, registration=generation)
            if action == "drain":
                first.call("POST", API + "/nodes/drain", dict(nodeId=first.name, draining=True), status=204)
            else:
                first.stop(crash=action == "crash")
            self.assertTrue(link.ended.wait(10), action)
            # 请客户端改连时说明错开的时间，不用等它自己发现连接断开。
            self.assertEqual(any(line.startswith("retry:") for line in link.lines), action == "drain")
            time.sleep(GRACE + 1)
            self.assertEqual((self.ports(), self.removed()), ([8001], []), action)
            if action == "drain":
                first.call("POST", API + "/nodes/drain", dict(nodeId=first.name, draining=False), status=204)
                eventually(lambda: first.call("GET", "/health", token=None, status=None) == 200, "取消后没有恢复")
            elif action == "crash":
                time.sleep(3)
                first.start(first.base, **self.settings)

    # LocalDB 只接受本机管道连接，无法在中间切断。SQL Server 的这个场景用容器中的正式版本验证。
    @unittest.skipUnless(os.environ.get("ORBIT_TEST_PROVIDER") and "(localdb)" not in os.environ["ORBIT_TEST_CONNECTION_STRING"].lower(),
                         "需要通过 TCP 连接的外部数据库")
    def test_keeps_instances_while_the_database_is_down(self):
        """数据库中断期间无法确认实例是否还在续约，不提前移除，也不接受新的连接。"""
        target, rewrite = through(os.environ["ORBIT_TEST_CONNECTION_STRING"], os.environ["ORBIT_TEST_PROVIDER"].lower())
        database = Forwarder(target)
        self.addCleanup(database.close)
        for node in self.nodes:
            node.stop()
            node.start(node.base, **dict(self.settings, Orbit__ConnectionString=rewrite(database.port)))
        generations = {port: self.register(port) for port in (8001, 8002, 8003, 8004)}
        links = {port: self.link(port, registration=value) for port, value in generations.items()}
        time.sleep(2)
        database.switch("down")
        time.sleep(2)
        links[8001].cut()
        time.sleep(GRACE + 1)
        self.nodes[0].get(CONNECTION, dict(self.address(8001), registration=generations[8001]), token=WRITER, status=503)
        self.assertFalse(links[8002].ended.is_set())
        database.switch("up")
        eventually(lambda: self.nodes[1].call("GET", "/health", token=None, status=None) == 200, "恢复后没有就绪", 20)
        eventually(lambda: self.nodes[0].call("GET", "/health", token=None, status=None) == 200, "恢复后没有就绪", 20)
        # 写回中断期间的登记时会顺延租约。在此之前断开的实例无法确认是否仍在运行，改为等租约到期。
        for node in self.nodes:
            eventually(lambda: scrape(node)["orbit_outage_registry_serving"] == 0, "恢复后没有写回登记", 20)
        self.assertEqual((self.ports(), self.removed()), ([8001, 8002, 8003, 8004], []))
        # 跨过整个中断的连接继续有效。
        links[8002].cut()
        eventually(lambda: self.removed() == [8002], "恢复后没有移除退出的进程", GRACE + 5)


if __name__ == "__main__":
    unittest.main(verbosity=2)
