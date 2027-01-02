"""构建 Release 后运行 python3 tests/resolver.py。通过 UDP 和 TCP 查询 DNS，核对记录、长度限制、错误内容和断库期间的答复。"""
import os
import random
import secrets
import socket
import struct
import subprocess
import tempfile
import time
import unittest

from cluster import DLL, PROJECT, Node, eventually
from load import scrape
from orbit_http import INSTANCES, NAMESPACES
from outage import Forwarder, through

A, AAAA, SRV = 1, 28, 33
OK, UNKNOWN, REFUSED = 0, 3, 5


def free_port():
    """找一个 UDP 和 TCP 都可用的端口。"""
    while True:
        with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as udp, socket.socket() as tcp:
            udp.bind(("127.0.0.1", 0))
            try:
                tcp.bind(udp.getsockname())
                return udp.getsockname()[1]
            except OSError:
                continue


def question(name, kind, payload=None):
    labels = b"".join(bytes([len(label)]) + label.encode() for label in name.split("."))
    extension = b"\0" + struct.pack("!HHIH", 41, payload, 0, 0) if payload else b""
    return secrets.token_bytes(2) + struct.pack("!HHHHH", 0x0100, 1, 0, 0, bool(payload)) + labels + b"\0" + struct.pack("!HH", kind, 1) + extension


def skip_name(data, at):
    while data[at]:
        if data[at] >= 0xC0:
            return at + 2
        at += data[at] + 1
    return at + 1


def parse(data):
    """返回结果、是否截断和各条记录。地址为文本，SRV 为权重、端口和目标。"""
    flags, questions, answers, zones, _ = struct.unpack("!HHHHH", data[2:12])
    at = 12
    for _ in range(questions):
        at = skip_name(data, at) + 4
    records = []
    for index in range(answers + zones):
        at = skip_name(data, at)
        kind, _, ttl, size = struct.unpack("!HHIH", data[at:at + 10])
        value = data[at + 10:at + 10 + size]
        at += 10 + size
        if index >= answers:
            continue
        if kind in (A, AAAA):
            records.append(socket.inet_ntop(socket.AF_INET if kind == A else socket.AF_INET6, value))
        elif kind == SRV:
            labels, place = [], 6
            while value[place]:
                labels.append(value[place + 1:place + 1 + value[place]].decode())
                place += value[place] + 1
            records.append((*struct.unpack("!HH", value[2:6]), ".".join(labels)))
        assert ttl == 1, ttl
    return flags & 0xF, bool(flags & 0x0200), sorted(records)


class Resolver(unittest.TestCase):
    def setUp(self):
        data = tempfile.TemporaryDirectory()
        self.addCleanup(data.cleanup)
        cluster = "dns-" + secrets.token_hex(8)
        self.nodes = [Node(data.name, cluster, f"dns-{index}") for index in range(2)]
        self.places = {}
        for node in self.nodes:
            self.addCleanup(node.stop)
            self.places[node] = ("127.0.0.1", free_port())

    def start(self, **settings):
        for node in self.nodes:
            node.start(Orbit__Dns__Listen="%s:%d" % self.places[node], Orbit__Dns__Namespaces="public,prod", Orbit__Dns__TtlSeconds="1", **settings)

    def register(self, service, ip, port, node=0, **values):
        self.nodes[node].call("POST", INSTANCES, dict(dict(service=service, ip=ip, port=port, ephemeral=False), **values), status=201)

    def ask(self, name, kind=A, node=0, payload=1232):
        request = question(name, kind, payload)
        with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as link:
            link.settimeout(5)
            link.sendto(request, self.places[self.nodes[node]])
            reply = link.recv(65535)
        self.assertEqual(reply[:2], request[:2])
        self.assertLessEqual(len(reply), payload or 512)
        return parse(reply)

    def ask_tcp(self, *requests, node=0):
        """在一条连接上依次查询。"""
        found = []
        with socket.create_connection(self.places[self.nodes[node]], timeout=5) as link, link.makefile("rb") as stream:
            for name, kind in requests:
                request = question(name, kind)
                link.sendall(struct.pack("!H", len(request)) + request)
                found.append(parse(stream.read(struct.unpack("!H", stream.read(2))[0])))
        return found

    def test_answers_from_every_node(self):
        """两个节点都能答复。注册、停用和注销在缓存时间之后体现，长列表改用 TCP 取得完整结果。"""
        self.start()
        first, second = self.nodes
        self.assertEqual(self.ask("orders.orbit"), (UNKNOWN, False, []))
        first.call("PUT", NAMESPACES, dict(namespaceId="prod", description=""), status=204)
        for port in (80, 81):
            self.register("orders", "10.0.0.1", port, weight=port - 79)
        self.register("orders", "2001:db8::5", 82)
        self.register("orders", "10.0.0.2", 80, group="shop", namespaceId="prod")
        for node in (0, 1):
            eventually(lambda: self.ask("orders.orbit", node=node) == (OK, False, ["10.0.0.1"]), "注册后查询不到")
            self.assertEqual(self.ask("Orders.ORBIT", AAAA, node), (OK, False, ["2001:db8::5"]))
            self.assertEqual(self.ask("orders.shop.prod.orbit", node=node), (OK, False, ["10.0.0.2"]))
            self.assertEqual(self.ask("_http._tcp.orders.orbit", SRV, node), (OK, False, [
                (1, 80, "ip-10-0-0-1.addr.orbit"), (1, 82, "ip-20010db8000000000000000000000005.addr.orbit"), (2, 81, "ip-10-0-0-1.addr.orbit")]))
            self.assertEqual(self.ask("ip-10-0-0-1.addr.orbit", node=node), (OK, False, ["10.0.0.1"]))
            self.assertEqual(self.ask("example.com", node=node), (REFUSED, False, []))

        for values in (dict(ip="10.0.0.1", port=80), dict(ip="10.0.0.1", port=81)):
            second.call("PATCH", INSTANCES, dict(values, service="orders", enabled=False))
        for node in (0, 1):
            eventually(lambda: self.ask("orders.orbit", node=node) == (OK, False, []), "停用后仍能查询")
        first.call("DELETE", INSTANCES, dict(service="orders", ip="2001:db8::5", port=82), status=204)
        eventually(lambda: self.ask("orders.orbit", AAAA, 1) == (OK, False, []), "注销后仍能查询")

        items = [dict(service="large", ip=f"10.1.{index // 250}.{index % 250}", port=80, ephemeral=False) for index in range(400)]
        for start in range(0, len(items), 100):
            first.call("POST", INSTANCES + "/batch", dict(action="register", items=items[start:start + 100]))
        expected = sorted(item["ip"] for item in items)
        eventually(lambda: self.ask_tcp(("large.orbit", A)) == [(OK, False, expected)], "长列表不完整")
        eventually(lambda: self.ask_tcp(("large.orbit", A), ("missing.orbit", A), ("large.orbit", A), node=1) ==
                   [(OK, False, expected), (UNKNOWN, False, []), (OK, False, expected)], "另一个节点的长列表不完整")
        seen = set()
        for _ in range(40):
            code, truncated, found = self.ask("large.orbit", payload=None)
            self.assertEqual((code, truncated), (OK, True))
            seen |= set(found)
        # 每次只放得下约三十个，顺序打乱后多次查询能覆盖大部分实例。
        self.assertGreater(len(seen), 300)
        rows = scrape(first)
        self.assertGreater(rows['orbit_dns_queries_total{result="answered"}'], 40)
        self.assertEqual(rows['orbit_dns_queries_total{result="failed"}'], 0)

    def test_survives_garbage(self):
        """错误内容、占满的 TCP 连接和中途断开都不影响正常查询。"""
        self.start(Orbit__Limits__Mode="Enforce", Orbit__Limits__ReadsPerSecond="100000")
        self.register("orders", "10.0.0.1", 80)
        eventually(lambda: self.ask("orders.orbit")[2] == ["10.0.0.1"], "注册后查询不到")
        place = self.places[self.nodes[0]]
        with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as link:
            for _ in range(3000):
                packet = bytearray(question("orders.orbit", A, 4096))
                for _ in range(random.randint(1, 6)):
                    packet[random.randrange(len(packet))] = random.randrange(256)
                link.sendto(packet[:random.randint(0, len(packet))] if random.random() < 0.3 else packet, place)
            link.sendto(os.urandom(5000), place)
        links = [socket.create_connection(place, timeout=5) for _ in range(250)]
        for index, link in enumerate(links):
            self.addCleanup(link.close)
            try:
                link.sendall(os.urandom(index % 5))
            except OSError:
                pass
        eventually(lambda: self.ask("orders.orbit") == (OK, False, ["10.0.0.1"]), "收到错误内容后不再答复")
        for link in links:
            link.close()
        eventually(lambda: self.answers_tcp("orders.orbit"), "连接释放后仍不接受 TCP 查询")
        self.assertEqual(scrape(self.nodes[0])['orbit_dns_queries_total{result="failed"}'], 0)

    def answers_tcp(self, name):
        try:
            return self.ask_tcp((name, A)) == [(OK, False, ["10.0.0.1"])]
        except (OSError, struct.error):
            return False

    def test_settings_are_checked_at_startup(self):
        """端口被占用、地址不完整和没有允许远程访问时启动失败，并说明原因。"""
        node = self.nodes[0]
        with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as taken:
            taken.bind(("127.0.0.1", 0))
            for listen, suffix in (("127.0.0.1:%d" % taken.getsockname()[1], "orbit"), ("127.0.0.1", "orbit"), ("0.0.0.0:8653", "orbit"),
                                   ("127.0.0.1:%d" % free_port(), "orbit.")):
                env = {name: value for name, value in os.environ.items() if not name.lower().startswith("orbit__")}
                env.update(ASPNETCORE_URLS="http://127.0.0.1:0", Orbit__DataDirectory=node.data, Orbit__Dns__Listen=listen, Orbit__Dns__Suffix=suffix)
                result = subprocess.run([os.environ.get("DOTNET", "dotnet"), str(DLL)], cwd=PROJECT, env=env, capture_output=True, timeout=60)
                self.assertNotEqual(result.returncode, 0, listen)
                self.assertIn(b"DNS" if suffix == "orbit" and listen.count(":") and listen[0] == "1" else b"Orbit__Dns__", result.stdout + result.stderr)

    # LocalDB 只接受本机管道连接，无法在中间切断。
    @unittest.skipUnless(os.environ.get("ORBIT_TEST_PROVIDER") and "(localdb)" not in os.environ["ORBIT_TEST_CONNECTION_STRING"].lower(),
                         "需要通过 TCP 连接的外部数据库")
    def test_answers_while_the_database_is_down(self):
        """数据库中断期间继续答复，中断期间注册的实例也能查询。"""
        target, rewrite = through(os.environ["ORBIT_TEST_CONNECTION_STRING"], os.environ["ORBIT_TEST_PROVIDER"].lower())
        database = Forwarder(target)
        self.addCleanup(database.close)
        self.start(Orbit__ConnectionString=rewrite(database.port))
        self.register("orders", "10.0.0.1", 80)
        for node in (0, 1):
            eventually(lambda: self.ask("orders.orbit", node=node)[2] == ["10.0.0.1"], "注册后查询不到")
        # 节点需要先取得一份完整的登记副本。
        time.sleep(3)
        database.switch("down")
        deadline, failed = time.monotonic() + 8, []
        while time.monotonic() < deadline:
            for node in (0, 1):
                if (found := self.ask("orders.orbit", node=node)) != (OK, False, ["10.0.0.1"]):
                    failed.append(found)
            time.sleep(0.1)
        self.assertEqual(failed, [])
        address = dict(service="late", ip="10.0.0.9", port=80)
        eventually(lambda: self.nodes[1].call("POST", INSTANCES, address, status=None) in (200, 201), "中断期间不能注册", 20)
        for node in (0, 1):
            eventually(lambda: self.ask("late.orbit", node=node)[2] == ["10.0.0.9"], "中断期间注册的实例查询不到")


if __name__ == "__main__":
    unittest.main(verbosity=2)
