"""Python、Node.js、Go 和 Java SDK 的共用验收测试。

各语言的驱动程序执行相同的命令，由这里核对结果。先构建服务端 Release，再运行：
python3 tests/sdks.py [python] [node] [go] [java]
"""

from concurrent.futures import ThreadPoolExecutor
from http.client import HTTPConnection
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import secrets
import shutil
import socket
import subprocess
import sys
import tempfile
import threading
import time
import unittest
from urllib.parse import parse_qs, urlsplit

from cluster import ADMIN, READER, RUN, WRITER, Node, eventually
from load import scrape
from orbit_http import API, CONFIGS, INSTANCES


ACCOUNTS = API + "/accounts"
ROOT = Path(__file__).resolve().parents[1]
SDK = ROOT / "sdk"
BUILD = tempfile.TemporaryDirectory()
DRIVERS = {
    "python": [sys.executable, "-B", str(SDK / "python/tests/driver.py")],
    "node": ["node", str(SDK / "node/test/driver.mjs")],
    "go": [str(Path(BUILD.name) / "driver")],
    "java": ["java", "-cp", os.pathsep.join(str(SDK / "java/target" / part) for part in ("classes", "test-classes", "lib/*")),
             "io.github.smallpeanutbaby.orbit.Driver"],
}
BUILDS = {
    "go": (["go", "build", "-o", str(Path(BUILD.name) / "driver"), "./internal/driver"], SDK / "go"),
    "java": (["mvn", "-q", "-B", "test-compile", "dependency:copy-dependencies", "-DoutputDirectory=target/lib"], SDK / "java"),
}


class Driver:
    """一个 SDK 进程。命令按编号对应结果，通知按订阅名称分别保存。"""

    def __init__(self, language, **options):
        self.proc = subprocess.Popen(DRIVERS[language], stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True, encoding="utf-8")
        self.lock = threading.Condition()
        self.results, self.events, self.number = {}, [], 0
        self.proc.stdin.write(json.dumps(options) + "\n")
        self.proc.stdin.flush()
        threading.Thread(target=self._read, daemon=True).start()
        self.wait(lambda: any(row.get("event") == "ready" for row in self.events), "驱动程序没有启动", 20)

    def _read(self):
        for line in self.proc.stdout:
            row = json.loads(line)
            with self.lock:
                if "id" in row:
                    self.results[row["id"]] = row
                else:
                    self.events.append(row)
                self.lock.notify_all()

    def wait(self, check, message, timeout=15):
        with self.lock:
            if not self.lock.wait_for(check, timeout):
                raise AssertionError(f"{message}，已收到 {self.events[-6:]}")

    def call(self, op, name=None, **fields):
        self.number += 1
        number = self.number
        self.proc.stdin.write(json.dumps(dict(fields, id=number, op=op, name=name)) + "\n")
        self.proc.stdin.flush()
        self.wait(lambda: number in self.results, f"{op} 没有返回", 30)
        row = self.results.pop(number)
        return row["error"] if row.get("error") else row.get("result")

    def seen(self, name):
        return [row.get("value", row) for row in self.events if row.get("name") == name]

    def until(self, name, check, message, timeout=15):
        """等到最近一次通知满足条件，返回该通知。"""
        def last():
            rows = self.seen(name)
            return bool(rows) and check(rows[-1])
        self.wait(last, message, timeout)
        return self.seen(name)[-1]

    def stop(self, crash=False):
        if crash:
            self.proc.kill()
        self.proc.stdin.close()
        self.proc.wait(timeout=20)
        self.proc.stdout.close()


class Stub:
    """返回固定配置的节点，模拟连不上数据库时用副本响应。status 为 429 时拒绝全部请求。stall 为真时只发送一半正文，然后停住。"""

    def __init__(self, content, captured=None, status=200, stall=False):
        self.done = threading.Event()
        done = self.done

        class Handler(BaseHTTPRequestHandler):
            def do_GET(self):
                if "/stream" in self.path or status != 200:
                    self.send_error(429 if status == 429 else 503)
                    return
                body = content and json.dumps(dict(namespaceId="n", group="g", key="k", format="text", content=content,
                                       revision=3, modifiedAt=1)).encode()
                self.send_response(200)
                if body is None:
                    body = b"<html>login</html>"
                if captured:
                    self.send_header("X-Orbit-Captured-At", str(captured))
                self.send_header("Content-Length", str(len(body)))
                self.end_headers()
                if stall:
                    self.wfile.write(body[:len(body) // 2])
                    self.wfile.flush()
                    done.wait(60)
                    return
                self.wfile.write(body)

            def do_PUT(self):
                self.send_error(429)

            def do_POST(self):
                self.send_error(status)

            def log_message(self, *_):
                pass

        self.server = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        self.server.daemon_threads = True
        self.url = f"http://127.0.0.1:{self.server.server_port}"
        threading.Thread(target=self.server.serve_forever, daemon=True).start()

    def stop(self):
        self.done.set()
        self.server.shutdown()
        self.server.server_close()


class Script:
    """按给定步骤推送事件的节点。configs 中的正文为整数时，读取它返回这个状态码。"""

    def __init__(self, configs, *connections):
        self.configs, self.connections, self.opened, self.done = configs, connections, 0, threading.Event()
        # 依次记录读取和写入，以及读取声明可以接受多久以前的内容。
        self.calls = []
        script = self

        class Handler(BaseHTTPRequestHandler):
            def do_GET(self):
                path = urlsplit(self.path)
                if path.path.endswith("/stream"):
                    self.stream()
                    return
                script.calls.append((path.path, self.headers.get("Cache-Control")))
                if path.path.endswith("/instances"):
                    self.reply(200, dict(items=[], protected=False))
                    return
                key = parse_qs(path.query).get("key", [""])[0]
                content = script.configs.get(key, 404)
                if isinstance(content, int):
                    self.reply(content, dict(detail="失败", code="test"))
                else:
                    self.reply(200, dict(namespaceId="n", group="g", key=key, format="text", content=content, revision=3, modifiedAt=1))

            def do_PUT(self):
                body = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
                script.calls.append(("PUT", self.headers.get("Cache-Control")))
                self.reply(200, dict(body, revision=3, modifiedAt=1))

            def reply(self, status, value):
                body = json.dumps(value).encode()
                self.send_response(status)
                self.send_header("Content-Length", str(len(body)))
                self.end_headers()
                self.wfile.write(body)

            def stream(self):
                number, script.opened = script.opened, script.opened + 1
                self.send_response(200)
                self.send_header("Content-Type", "text/event-stream")
                self.send_header("Connection", "close")
                self.end_headers()
                for event in script.connections[min(number, len(script.connections) - 1)]:
                    if isinstance(event, (int, float)):
                        script.done.wait(event)
                        continue
                    name, data = event
                    try:
                        # 名称可以带有其他字段，例如 retry。
                        prefix = name if "\n" in name else "event: " + name
                        self.wfile.write(f"{prefix}\ndata: {json.dumps(data)}\n\n".encode())
                        self.wfile.flush()
                    except OSError:
                        return

            def log_message(self, *_):
                pass

        self.server = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        self.server.daemon_threads = True
        self.url = f"http://127.0.0.1:{self.server.server_port}"
        threading.Thread(target=self.server.serve_forever, daemon=True).start()

    def stop(self):
        self.done.set()
        self.server.shutdown()
        self.server.server_close()


class Split:
    """负载均衡。订阅固定转给第一个节点，其他请求固定转给第二个节点，后者总是稍晚才发现变更。"""

    def __init__(self, first, second):
        class Handler(BaseHTTPRequestHandler):
            def do_GET(self):
                target = urlsplit(first if urlsplit(self.path).path.endswith("/stream") else second)
                link = HTTPConnection(target.hostname, target.port, timeout=20)
                try:
                    link.request("GET", self.path, headers={name: value for name, value in self.headers.items() if name.lower() not in ("host", "connection")})
                    response = link.getresponse()
                    self.send_response(response.status)
                    for name, value in response.getheaders():
                        if name.lower() not in ("transfer-encoding", "connection", "content-length"):
                            self.send_header(name, value)
                    self.send_header("Connection", "close")
                    self.end_headers()
                    while data := response.read1(65536):
                        self.wfile.write(data)
                        self.wfile.flush()
                except OSError:
                    pass
                finally:
                    link.close()

            def log_message(self, *_):
                pass

        self.server = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        self.server.daemon_threads = True
        self.url = f"http://127.0.0.1:{self.server.server_port}"
        threading.Thread(target=self.server.serve_forever, daemon=True).start()

    def stop(self):
        self.server.shutdown()
        self.server.server_close()


class Lagging:
    """登记落后的节点。转发全部请求，missing 大于 0 时先按次数对续约回答实例不存在。"""

    def __init__(self, target):
        self.missing = 0
        lagging, address = self, urlsplit(target)

        class Handler(BaseHTTPRequestHandler):
            def forward(self):
                body = self.rfile.read(int(self.headers.get("Content-Length") or 0))
                if self.path.endswith("/heartbeat") and lagging.missing > 0:
                    lagging.missing -= 1
                    self.reply(404, json.dumps(dict(detail="实例不存在。", code="instance_not_found")).encode())
                    return
                link = HTTPConnection(address.hostname, address.port, timeout=20)
                link.request(self.command, self.path, body, {name: value for name, value in self.headers.items() if name.lower() not in ("host", "connection")})
                response = link.getresponse()
                self.reply(response.status, response.read())
                link.close()

            def reply(self, status, body):
                self.send_response(status)
                self.send_header("Content-Type", "application/json")
                self.send_header("Content-Length", str(len(body)))
                self.end_headers()
                self.wfile.write(body)

            do_GET = do_POST = do_DELETE = forward

            def log_message(self, *_):
                pass

        self.server = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        self.server.daemon_threads = True
        self.url = f"http://127.0.0.1:{self.server.server_port}"
        threading.Thread(target=self.server.serve_forever, daemon=True).start()

    def stop(self):
        self.server.shutdown()
        self.server.server_close()


def unused_port():
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        return sock.getsockname()[1]


class SdkTests(unittest.TestCase):
    language = None

    def setUp(self):
        data = tempfile.TemporaryDirectory()
        self.addCleanup(data.cleanup)
        cluster = "sdks-" + secrets.token_hex(8)
        self.nodes = [Node(data.name, cluster, name) for name in ("first", "second")]
        for node in self.nodes:
            self.addCleanup(node.stop)
            node.start()
        self.scope = dict(namespaceId="orders-" + RUN, group="shop")

    def driver(self, nodes=None, **options):
        fields = dict(nodes=nodes or [node.base for node in self.nodes], username="writer", password=WRITER,
                      namespace=self.scope["namespaceId"], group=self.scope["group"])
        driver = Driver(self.language, **dict(fields, **options))
        self.addCleanup(lambda: driver.proc.poll() is None and driver.stop(crash=True))
        return driver

    def test_configs(self):
        """读写、错误码、变更通知、灰度标签，以及密码错误时结束订阅。"""
        sdk = self.driver(labels=dict(region="hz", env="test"), clientId="client-1")
        self.assertEqual(sdk.call("get", key="missing"), dict(status=404, code="config_not_found"))
        sdk.call("watch", "color", key="主题 & 颜色")
        sdk.until("color", lambda value: value is None, "不存在的配置没有通知")
        text = "颜色: 蓝\n备注: a+b=c%20 \"引号\" 😀\n"
        first = sdk.call("put", key="主题 & 颜色", content=text, format="yaml", expected=0)
        self.assertEqual((first["content"], first["format"], first["copied"]), (text, "yaml", False))
        self.assertEqual(sdk.call("get", key="主题 & 颜色"), first)
        self.assertEqual(sdk.until("color", lambda value: value, "没有收到新配置"), first)
        self.assertEqual(sdk.call("put", key="主题 & 颜色", content="x", expected=0), dict(status=409, code="config_changed"))

        # 指定 region=hz 的客户端读到候选版本，其他客户端仍读正式版本。
        other = self.driver(labels=dict(region="sh"))
        other.call("watch", "color", key="主题 & 颜色")
        other.until("color", lambda value: value, "没有收到正式版本")
        key = dict(self.scope, key="主题 & 颜色")
        release = self.nodes[0].call("POST", CONFIGS + "/releases", dict(key, format="yaml", content="颜色: 绿",
                                     expectedRevision=first["revision"], targets=dict(labels=dict(region=["hz"]))), token=WRITER)
        self.nodes[0].call("POST", f"{CONFIGS}/releases/{release['id']}/approve?namespaceId={self.scope['namespaceId']}", token=ADMIN)
        sdk.until("color", lambda value: value and value["content"] == "颜色: 绿", "指定标签的客户端没有收到灰度版本")
        self.assertEqual(other.call("get", key="主题 & 颜色"), first)
        self.assertEqual(other.seen("color"), [first])

        sdk.call("close", "color")
        count = len(sdk.seen("color"))
        self.nodes[1].call("POST", f"{CONFIGS}/releases/{release['id']}/cancel?namespaceId={self.scope['namespaceId']}", token=ADMIN)
        other.call("delete", key="主题 & 颜色")
        other.until("color", lambda value: value is None, "删除后没有通知")
        self.assertEqual(len(sdk.seen("color")), count)

        denied = self.driver(password="wrong-" + secrets.token_hex(16))
        self.assertEqual(denied.call("get", key="color")["status"], 401)
        denied.call("watch", "color", key="color")
        self.assertEqual(denied.until("color", lambda row: row, "密码错误没有报告")["status"], 401)

    def test_registration(self):
        """续约、管理员修改设置、被移除后重新注册、崩溃后重启、地址被占用和注销。"""
        sdk, watcher = self.driver(), self.driver(username="reader", password=READER)
        watcher.call("follow", "orders", service="orders")
        watcher.until("orders", lambda items: items == [], "没有收到空列表")
        host = dict(self.scope, service="orders", zone="east", ip="10.0.0.1", port=8080)
        sdk.call("register", "main", service="orders", ip="10.0.0.1", port=8080, zone="east", weight=2, metadata={"版本": "1"})
        items = watcher.until("orders", lambda items: items, "没有发现新实例")
        self.assertEqual(items, [dict(address="10.0.0.1:8080", zone="east", weight=2, healthy=True)])
        self.assertEqual(watcher.call("discover", service="orders"), items)
        self.assertEqual(watcher.call("discover", service="orders", zones=["west"]), [])
        # 超过租期后仍然健康，说明心跳正常。
        time.sleep(5)
        self.assertEqual(watcher.call("discover", service="orders"), items)

        self.nodes[0].call("PATCH", INSTANCES, dict(host, weight=7), token=ADMIN)
        watcher.until("orders", lambda items: items and items[0]["weight"] == 7, "没有收到新权重")
        time.sleep(5)
        self.assertEqual(watcher.call("discover", service="orders")[0]["weight"], 7)
        self.nodes[0].call("DELETE", INSTANCES, host, token=ADMIN, status=204)
        eventually(lambda: watcher.call("discover", service="orders"), "被移除的实例没有重新注册")

        # 其他进程不能占用同一地址，也不影响原来的注册。
        rival = self.driver()
        self.assertEqual(rival.call("register", "main", service="orders", ip="10.0.0.1", port=8080, zone="east"),
                         dict(status=409, code="instance_exists"))
        self.assertEqual(rival.call("register", "ipv6", service="orders", ip="fd00::1", port=9090), None)
        eventually(lambda: len(watcher.call("discover", service="orders")) == 2, "没有发现第二个实例")
        rival.stop(crash=True)
        restarted = self.driver()
        restarted.call("register", "ipv6", service="orders", ip="fd00::1", port=9090, weight=9, takeover=20)
        items = watcher.until("orders", lambda items: any(item["weight"] == 9 for item in items), "崩溃后没有重新注册")
        self.assertIn("[fd00::1]:9090", [item["address"] for item in items])
        picks = watcher.call("pick", service="orders", times=1000)
        self.assertEqual(set(picks), {"10.0.0.1:8080", "[fd00::1]:9090"})
        # 重新注册后权重回到 2，另一个为 9，期望占比 82%。下限留出随机抽样的波动。
        self.assertGreater(picks["[fd00::1]:9090"], 720)
        self.assertLess(picks["[fd00::1]:9090"], 910)

        sdk.call("close", "main")
        restarted.call("close", "ipv6")
        watcher.until("orders", lambda items: items == [], "注销后仍在列表中")
        self.assertEqual([row for row in sdk.events if row.get("event") == "error"], [])

    def test_registration_changes_node(self):
        """首次注册时节点连不上数据库或已经停机，依次改用其他节点。都不可用时报告错误。"""
        down = Stub(None, status=503)
        self.addCleanup(down.stop)
        dead = f"http://127.0.0.1:{unused_port()}"
        sdk = self.driver(nodes=[down.url, dead, self.nodes[0].base])
        self.assertEqual(sdk.call("register", "main", service="orders", ip="10.0.0.3", port=8080), None)
        self.assertEqual(len(sdk.call("discover", service="orders")), 1)
        lost = self.driver(nodes=[down.url, dead])
        self.assertIn(lost.call("register", "main", service="orders", ip="10.0.0.4", port=8080)["status"], (0, 503))

    def test_registration_survives_a_lagging_node(self):
        """个别节点误报实例不存在时，核对后继续续约，不会当作地址已被占用而停止。"""
        lagging = Lagging(self.nodes[0].base)
        self.addCleanup(lagging.stop)
        sdk = self.driver(nodes=[lagging.url])
        host = dict(self.scope, service="orders", zone="DEFAULT", ip="10.0.0.5", port=8080)
        self.assertEqual(sdk.call("register", "main", service="orders", ip="10.0.0.5", port=8080), None)
        owner = self.nodes[0].get(INSTANCES, host)["metadata"]
        lagging.missing = 2
        eventually(lambda: lagging.missing == 0, "没有继续续约", timeout=15)
        # 超过租期后仍然健康，代次也没有改变。
        time.sleep(5)
        current = self.nodes[0].get(INSTANCES, host)
        self.assertEqual((current["healthy"], current["metadata"]), (True, owner))
        self.assertEqual([row for row in sdk.events if row.get("event") == "error"], [])

    def test_remove_on_disconnect(self):
        """进程崩溃后不必等到租约过期就移除实例。节点停机、被移除后重新注册和正常退出都不会误删。"""
        for node in self.nodes:
            node.stop()
            # 租约时长记录在数据库中，换一个集群才能使用较长的租约。
            node.cluster += "-long"
            node.start(Orbit__UnhealthyAfterMs="15000", Orbit__ExpireAfterMs="30000", Orbit__DisconnectGraceMs="1000")

        def ports():
            items = self.nodes[1].get("/api/v1/services/instances", dict(self.scope, service="orders"))["items"]
            return sorted(item["port"] for item in items)

        def connected(count, nodes=self.nodes):
            eventually(lambda: sum(scrape(node)["orbit_instance_connections"] for node in nodes) == count, f"连接数没有变为 {count}", 20)

        def removed():
            rows = self.nodes[1].get("/api/v1/audit", dict(namespaceId=self.scope["namespaceId"], limit=100), token=ADMIN)["items"]
            return sorted(row["target"].rsplit(":", 1)[-1] for row in rows
                          if (row["action"], row["actor"]) == ("instance.disconnect", "system:connection"))

        sdks = {port: self.driver() for port in (8001, 8002, 8003, 8004)}
        for port, sdk in sdks.items():
            self.assertIsNone(sdk.call("register", "main", service="orders", ip="10.0.0.1", port=port, linked=port != 8004))
        connected(3)
        sdks[8001].stop(crash=True)
        sdks[8004].stop(crash=True)
        eventually(lambda: ports() == [8002, 8003, 8004], "崩溃的实例没有立即移除", 5)
        self.assertEqual(removed(), ["8001"])

        # 节点停机后改连另一个节点，实例一直保留。
        self.nodes[0].stop(crash=True)
        connected(2, self.nodes[1:])
        time.sleep(2)
        self.assertEqual(ports(), [8002, 8003, 8004])

        # 重新注册后代次改变，连接随之更换。
        self.nodes[1].call("DELETE", INSTANCES, dict(self.scope, service="orders", ip="10.0.0.1", port=8002), token=ADMIN, status=204)
        eventually(lambda: ports() == [8002, 8003, 8004], "没有重新注册", 10)
        connected(2, self.nodes[1:])
        time.sleep(2)
        self.assertEqual(ports(), [8002, 8003, 8004])
        sdks[8002].stop(crash=True)
        eventually(lambda: ports() == [8003, 8004], "重新注册的实例没有立即移除", 5)
        self.assertEqual(removed(), ["8001", "8002"])

        sdks[8003].call("close", "main")
        connected(0, self.nodes[1:])
        time.sleep(1.5)
        self.assertEqual((ports(), removed()), ([8004], ["8001", "8002"]))
        self.assertEqual([row for row in sdks[8003].events if row.get("event") == "error"], [])

    def test_patterns(self):
        """按模式订阅能发现新建的配置和服务。断线期间发生的删除在重连后补发，实例列表先保留一段时间。"""
        first, second = self.nodes
        url = first.base

        def put(key, content):
            second.call("PUT", CONFIGS, dict(self.scope, key=key, content=content))

        def host(service, number=1):
            return dict(self.scope, service=service, ip=f"10.6.0.{number}", port=80, ephemeral=False)

        def latest(name):
            """每个名称最近一次收到的内容。"""
            return {key: value for key, value in sdk.seen(name)}

        for key in ("app-a.json", "app-b.json", "app.yaml"):
            put(key, key)
        for service in ("order-a", "order-b", "billing"):
            second.call("POST", INSTANCES, host(service), status=201)
        sdk = self.driver(nodes=[url])
        sdk.call("watchAll", "configs", key="app-*.json")
        sdk.call("followAll", "services", service="order-*", grace=4)
        sdk.wait(lambda: {key: value["content"] for key, value in latest("configs").items()} == {"app-a.json": "app-a.json", "app-b.json": "app-b.json"},
                 "没有收到已有的配置")
        sdk.wait(lambda: {name: len(items) for name, items in latest("services").items()} == {"order-a": 1, "order-b": 1}, "没有收到已有的服务")

        put("app-c.json", "new")
        put("app-a.json", "changed")
        second.call("DELETE", CONFIGS, dict(self.scope, key="app-c.json"), status=204)
        sdk.wait(lambda: latest("configs")["app-a.json"]["content"] == "changed", "没有收到修改")
        put("app-c.json", "again")
        sdk.wait(lambda: (latest("configs").get("app-c.json") or {}).get("content") == "again", "没有发现新建的配置")
        for number in (1, 2):
            second.call("POST", INSTANCES, host("order-c", number), status=201)
        second.call("DELETE", INSTANCES, host("order-b"), status=204)
        sdk.wait(lambda: {name: len(items) for name, items in latest("services").items()} == {"order-a": 1, "order-b": 0, "order-c": 2},
                 "没有收到服务的变化")

        first.stop()
        count = len(sdk.seen("services"))
        second.call("DELETE", CONFIGS, dict(self.scope, key="app-b.json"), status=204)
        put("app-d.json", "offline")
        second.call("DELETE", INSTANCES, host("order-a"), status=204)
        second.call("DELETE", INSTANCES, host("order-c", 2), status=204)
        time.sleep(1)
        # 断线期间不能把列表清空。
        self.assertEqual(len(sdk.seen("services")), count)
        first.start(url=url)
        sdk.wait(lambda: latest("configs")["app-b.json"] is None and latest("configs").get("app-d.json"), "没有补发断线期间的变化", 25)
        sdk.wait(lambda: {name: len(items) for name, items in latest("services").items()} == {"order-a": 0, "order-b": 0, "order-c": 1},
                 "没有移除已经下线的实例", 25)
        keys = [key for key, _ in sdk.seen("configs")]
        self.assertEqual({keys.count(key) for key in ("app-b.json", "app-d.json")}, {1, 2})
        self.assertNotIn("app.yaml", keys)
        self.assertNotIn("billing", latest("services"))

        sdk.call("watchAll", "invalid", key="app-a.json")
        self.assertEqual(sdk.until("invalid", lambda row: row, "没有报告错误的模式")["status"], 400)
        self.assertEqual([row for row in sdk.events if row.get("event") == "error" and row["name"] != "invalid"], [])

    def test_partial_patterns(self):
        """个别配置不能读取时，其余配置照常通知。服务列表只收到一半就断线，已经消失的服务仍会通知。"""
        def script(configs, *connections):
            node = Script(configs, *connections)
            self.addCleanup(node.stop)
            return node

        def listed(*keys):
            return "configs", dict(items=[dict(key=key, revision=3) for key in keys])

        revoked = script(dict(a="1", b=403, c="3", d="4"), [listed("a", "b", "c"), ("config", dict(key="d", revision=3)), 60])
        data = tempfile.TemporaryDirectory()
        self.addCleanup(data.cleanup)
        sdk = self.driver(nodes=[revoked.url], snapshotDir=data.name)
        sdk.call("watchAll", "revoked", key="*")
        sdk.wait(lambda: len(sdk.seen("revoked")) == 3, "失去一个配置的权限后，没有收到其余配置")
        self.assertEqual([(key, value["content"]) for key, value in sdk.seen("revoked")], [("a", "1"), ("c", "3"), ("d", "4")])
        self.assertEqual(len(list(Path(data.name).glob("*.orbit"))), 3)

        damaged = script(dict(a="1", b=500, c="3"), [listed("a", "b", "c"), 60])
        sdk.call("close", "revoked")
        sdk = self.driver(nodes=[damaged.url])
        sdk.call("watchAll", "damaged", key="*")
        sdk.wait(lambda: [key for key, _ in sdk.seen("damaged")] == ["a", "c"], "一个配置损坏后，没有收到其余配置")
        damaged.configs["b"] = "2"
        sdk.wait(lambda: [key for key, _ in sdk.seen("damaged")] == ["a", "c", "b"], "配置恢复后没有通知")

        instance = dict(namespaceId="n", group="g", service="x", zone="DEFAULT", ip="10.7.0.1", port=80, weight=1, enabled=True,
                        healthy=True, ephemeral=True, metadata={}, lastBeat=1, stateTag="1")
        empty = ("services", dict(names=[]))
        broken = script({}, [("service", dict(service="x", items=[instance]))],
                        [("ping", {}), empty, 1.5, ("ping", {}), 60])
        sdk = self.driver(nodes=[broken.url])
        sdk.call("followAll", "broken", service="*", grace=1)
        sdk.wait(lambda: [len(items) for _, items in sdk.seen("broken")] == [1, 0], "没有通知已经消失的服务")
        self.assertEqual([row for row in sdk.events if row.get("event") == "error"], [])

    def test_empty_protection(self):
        """开启推空保护后，实例全部消失时保留最后一份列表，出现新实例后立即更新。按模式订阅逐个服务保护。"""
        def row(ip):
            return dict(namespaceId="n", group="g", service="x", zone="DEFAULT", ip=ip, port=80, weight=1, enabled=True,
                        healthy=True, ephemeral=True, metadata={}, lastBeat=1, stateTag=ip)

        def pushed(*ips):
            return "service", dict(service="x", items=[row(ip) for ip in ips])

        events = [pushed("10.7.0.1", "10.7.0.2"), ("services", dict(names=["x"])), ("ping", {}), pushed(), ("ping", {}), 1.5,
                  ("ping", {}), pushed("10.7.0.3"), 60]
        node = Script({}, events)
        self.addCleanup(node.stop)
        for protect, expected in ((True, [2, 1]), (False, [2, 0, 1])):
            sdk = self.driver(nodes=[node.url], emptyProtection=protect)
            sdk.call("follow", "one", service="x", grace=1)
            sdk.call("followAll", "all", service="*", grace=1)
            sdk.wait(lambda: len(sdk.seen("one")) == len(expected) == len(sdk.seen("all")), "没有收到新的实例")
            self.assertEqual([len(items) for items in sdk.seen("one")], expected)
            self.assertEqual([len(items) for _, items in sdk.seen("all")], expected)
            self.assertEqual(sdk.call("discover", service="x"), [])

    def test_override_file(self):
        """打开本地应急文件后立即改用其中的内容，关闭后恢复。文件写坏时保持原样，Orbit 全部停机时仍能切换和启动。"""
        data = tempfile.TemporaryDirectory()
        self.addCleanup(data.cleanup)
        path = Path(data.name) / "override.json"
        scope = self.scope
        first, second = self.nodes

        def host(service, number):
            return dict(scope, service=service, ip=f"10.8.0.{number}", port=80, ephemeral=False)

        def save(enabled, services=None, configs=None):
            path.write_text(json.dumps(dict(
                enabled=enabled,
                services=[dict(scope, service=name, instances=[dict(ip=f"10.9.0.{number}", port=81) for number in numbers])
                          for name, numbers in (services or {}).items()],
                configs=[dict(scope, key=key, content=content) for key, content in (configs or {}).items()])), encoding="utf-8")

        def latest(name):
            return {key: value for key, value in sdk.seen(name)}

        def addresses(items):
            return sorted(item["address"] for item in items)

        def remote(number):
            return [f"10.8.0.{number}:80"]

        def local(*numbers):
            return [f"10.9.0.{number}:81" for number in numbers]

        for key in ("app-a", "app-b"):
            first.call("PUT", CONFIGS, dict(scope, key=key, content=key))
        for number, service in enumerate(("order-a", "order-b"), 1):
            first.call("POST", INSTANCES, host(service, number), status=201)
        sdk = self.driver(overrideFile=str(path), emptyProtection=True)
        sdk.call("watch", "config", key="app-a")
        sdk.call("watchAll", "configs", key="app-*")
        sdk.call("follow", "service", service="order-a", grace=1)
        sdk.call("followAll", "services", service="order-*", grace=1)
        sdk.wait(lambda: len(latest("configs")) == len(latest("services")) == 2 and sdk.seen("config") and sdk.seen("service"), "没有收到 Orbit 的内容")

        # 只替换列出的内容，其余内容继续跟随 Orbit。
        save(True, {"order-a": [1, 2], "order-x": [3], "billing": [4]}, {"app-a": dict(size=1), "app-x": [1]})
        value = sdk.until("config", lambda value: value["local"], "没有改用文件中的配置")
        self.assertEqual((json.loads(value["content"]), value["format"], value["copied"]), (dict(size=1), "json", False))
        sdk.until("service", lambda items: addresses(items) == local(1, 2), "没有改用文件中的实例")
        sdk.wait(lambda: {key: value["local"] for key, value in latest("configs").items()} == {"app-a": True, "app-b": False, "app-x": True},
                 "按模式订阅没有改用文件中的配置")
        sdk.wait(lambda: {name: addresses(items) for name, items in latest("services").items()} ==
                 {"order-a": local(1, 2), "order-b": remote(2), "order-x": local(3)}, "按模式订阅没有改用文件中的实例")
        self.assertEqual(sdk.call("get", key="app-a"), value)
        self.assertEqual(addresses(sdk.call("discover", service="billing")), local(4))
        self.assertEqual(addresses(sdk.call("discover", service="order-b")), remote(2))
        self.assertEqual(sdk.call("get", key="app-b")["content"], "app-b")
        changed = sdk.call("put", key="app-a", content="changed")
        first.call("PUT", CONFIGS, dict(scope, key="app-b", content="newer"))
        sdk.wait(lambda: latest("configs")["app-b"]["content"] == "newer", "没有列出的配置不再更新")

        # 文件写到一半时保持原样。重复的内容不再通知，明确写入的空列表不受推空保护影响。
        counts = {name: len(sdk.seen(name)) for name in ("config", "configs", "service", "services")}
        path.write_text(path.read_text(encoding="utf-8")[:-20], encoding="utf-8")
        time.sleep(2.5)
        save(True, {"order-a": [], "order-x": [3], "billing": [4]}, {"app-a": dict(size=1), "app-x": [1]})
        sdk.until("service", lambda items: items == [], "没有使用空列表")
        sdk.wait(lambda: latest("services")["order-a"] == [], "按模式订阅没有使用空列表")
        self.assertEqual({name: len(sdk.seen(name)) - count for name, count in counts.items()}, dict(config=0, configs=0, service=1, services=1))

        save(False, {"order-a": [1]})
        self.assertEqual(sdk.until("config", lambda value: not value["local"], "关闭后没有恢复配置"), changed)
        sdk.until("service", lambda items: addresses(items) == remote(1), "关闭后没有恢复实例")
        sdk.wait(lambda: latest("configs").get("app-x") is None and latest("configs")["app-a"] == changed, "按模式订阅没有恢复配置")
        sdk.wait(lambda: {name: addresses(items) for name, items in latest("services").items()} ==
                 {"order-a": remote(1), "order-b": remote(2), "order-x": []}, "按模式订阅没有恢复实例")
        self.assertEqual(sdk.call("discover", service="billing"), [])

        # Orbit 全部停机后打开开关，运行中和新启动的应用都能使用。
        for node in (first, second):
            node.stop()
        save(True, {"order-a": [5]}, {"app-a": dict(size=5)})
        sdk.until("service", lambda items: addresses(items) == local(5), "停机后没有改用文件")
        started = self.driver(overrideFile=str(path))
        started.call("watch", "config", key="app-a")
        started.call("follow", "service", service="order-a", grace=1)
        self.assertEqual(json.loads(started.until("config", lambda value: value, "启动时没有使用文件中的配置", timeout=3)["content"]), dict(size=5))
        self.assertEqual(addresses(started.until("service", lambda items: items, "启动时没有使用文件中的实例", timeout=3)), local(5))
        self.assertEqual(started.call("get", key="app-b")["status"], 0)
        # Orbit 还没有恢复就关闭开关时，继续使用文件中的内容，不能变成空列表。
        path.unlink()
        time.sleep(3)
        self.assertEqual((len(started.seen("config")), len(started.seen("service"))), (1, 1))
        sdk.until("service", lambda items: addresses(items) == remote(1), "没有恢复停机前的列表")
        first.start(url=first.base)
        self.assertEqual(started.until("config", lambda value: not value["local"], "启动后没有恢复配置", timeout=25)["content"], "changed")
        started.until("service", lambda items: addresses(items) == remote(1), "启动后没有恢复实例", timeout=25)
        self.assertEqual([row for driver in (sdk, started) for row in driver.events if row.get("event") == "error"], [])

    def test_override_format(self):
        """应用启动时检查本地应急文件，报告出错的位置，不输出内容。各语言的规则相同。"""
        data = tempfile.TemporaryDirectory()
        self.addCleanup(data.cleanup)
        path = Path(data.name) / "override.json"
        sdk = self.driver()
        self.assertIsNone(sdk.call("check", path=str(path)))

        def service(**fields):
            return dict(services=[dict(dict(service="a", instances=[]), **fields)])

        def instance(**fields):
            return service(instances=[dict(ip="1.1.1.1", port=1), dict(dict(ip="1.1.1.2", port=2), **fields)])

        def config(**fields):
            return dict(configs=[dict(dict(key="a", content="secret", format="text"), **fields)])

        for content, reason in (
                ("{", "不是有效的 JSON"), ('{"a":1} secret', "不是有效的 JSON"), ([], "根节点"), (dict(enabled="secret"), "enabled"),
                (dict(services={}), "services"), (dict(services=["secret"]), "services[0]"),
                (service(service=" "), "services[0].service"), (service(instances=None), "services[0].instances"),
                (service(group=1), "services[0].group"), (dict(services=service()["services"] * 2), "services[1]"),
                (instance(ip=None), "services[0].instances[1].ip"), (instance(port=0), "services[0].instances[1].port"),
                (instance(port="80"), "services[0].instances[1].port"), (instance(port=80.5), "services[0].instances[1].port"),
                (instance(weight=-1), "services[0].instances[1].weight"), (instance(metadata=dict(a=1)), "services[0].instances[1].metadata"),
                (config(key=None), "configs[0].key"), (config(content=None), "configs[0].content"), (config(content=1), "configs[0].content"),
                (config(format=None), "configs[0].format"), (config(content={}, format="yaml"), "configs[0].format"),
                (dict(configs=config()["configs"] * 2), "configs[1]")):
            path.write_text(content if isinstance(content, str) else json.dumps(content), encoding="utf-8")
            message = sdk.call("check", path=str(path))
            self.assertIsInstance(message, str, content)
            self.assertIn(f"{reason} " if "." in reason or "[" in reason else reason, message)
            self.assertNotIn("secret", message)
        # 可以省略的字段、没有使用的字段和文件开头的 BOM 都不影响读取。
        path.write_text("\ufeff" + json.dumps(dict(instance(weight=0, zone="z", metadata=dict(a="1")), **config(), note="说明", enabled=None)), encoding="utf-8")
        self.assertIsNone(sdk.call("check", path=str(path)))

    def test_limited_node(self):
        """一个节点限流时，读取、写入和订阅都改用其他节点。全部限流时报告 429，启用快照后使用快照。"""
        def limited():
            node = Stub(None, status=429)
            self.addCleanup(node.stop)
            return node

        full = limited()
        data = tempfile.TemporaryDirectory()
        self.addCleanup(data.cleanup)
        sdk = self.driver(nodes=[full.url, self.nodes[0].base], snapshotDir=data.name)
        self.assertEqual(sdk.call("put", key="a", content="1")["content"], "1")
        other = self.driver(nodes=[full.url, self.nodes[0].base])
        other.call("watch", "a", key="a")
        other.until("a", lambda value: value and value["content"] == "1", "没有改用其他节点订阅", timeout=5)
        self.assertEqual(sdk.call("get", key="a")["content"], "1")
        self.assertEqual(self.driver(nodes=[full.url]).call("get", key="a")["status"], 429)

    def test_moves_when_asked(self):
        """节点请客户端改连时，不等连接断开就换到另一个节点，不按断线退避。"""
        def event(revision):
            return "config", dict(namespaceId="n", group="g", key="color", revision=revision)

        # 第二个节点上配置已经删除，收到删除说明已经换了节点。
        first = Script(dict(color="blue"), [event(3), ("retry: 0\nevent: ping", {}), 60])
        second = Script({}, [event(0), 60])
        for node in (first, second):
            self.addCleanup(node.stop)
        sdk = self.driver(nodes=[first.url, second.url])
        started = time.monotonic()
        sdk.call("watch", "color", key="color")
        sdk.wait(lambda: any(sdk.seen("color")), "没有收到配置")
        sdk.until("color", lambda value: value is None, "没有改连另一个节点", timeout=3)
        self.assertLess(time.monotonic() - started, 1.5)
        self.assertEqual((first.opened, second.opened), (1, 1))

    def test_large_service(self):
        """完整列表以压缩方式接收，内容和之后的变化都正确。"""
        host = dict(self.scope, service="large", port=8080, ephemeral=False, metadata={"version": "1.4.2", "owner": "测试"})
        with ThreadPoolExecutor(max_workers=8) as pool:
            list(pool.map(lambda i: self.nodes[0].call("POST", INSTANCES, dict(host, ip=f"10.2.0.{i}"), status=201), range(1, 201)))
        raw = len(json.dumps(self.nodes[0].get("/api/v1/services/instances", dict(self.scope, service="large"))))
        sdk = self.driver(nodes=[self.nodes[0].base])
        sdk.call("follow", "large", service="large")
        sdk.until("large", lambda items: len(items) == 200, "没有收到完整列表")
        self.assertLess(scrape(self.nodes[0])['orbit_push_bytes_total{kind="service"}'] * 2, raw)
        self.nodes[0].call("PATCH", INSTANCES, dict(host, ip="10.2.0.7", weight=9), token=ADMIN)
        sdk.until("large", lambda items: any(item["weight"] == 9 for item in items), "没有收到变化")

    def test_failover(self):
        """节点停机时切换。全部停机时保留实例列表，恢复后继续续约和通知。"""
        self.nodes[0].call("PUT", CONFIGS, dict(self.scope, key="color", content="blue"))
        urls = [node.base for node in self.nodes]
        sdk = self.driver(nodes=[f"http://127.0.0.1:{unused_port()}", *urls])
        sdk.call("watch", "color", key="color")
        sdk.call("follow", "orders", service="orders", grace=20)
        sdk.call("register", "main", service="orders", ip="10.0.0.1", port=8080)
        sdk.until("color", lambda value: value and value["content"] == "blue", "没有收到配置")
        sdk.until("orders", lambda items: len(items) == 1, "没有发现实例")
        self.nodes[0].stop(crash=True)
        self.assertEqual(sdk.call("get", key="color")["content"], "blue")
        self.nodes[1].call("PUT", CONFIGS, dict(self.scope, key="color", content="green"))
        sdk.until("color", lambda value: value["content"] == "green", "切换节点后没有收到变化")
        self.nodes[1].stop(crash=True)
        self.assertEqual(sdk.call("get", key="color")["status"], 0)
        time.sleep(5)
        for node, url in zip(self.nodes, urls):
            node.start(url=url)
        self.nodes[0].call("PUT", CONFIGS, dict(self.scope, key="color", content="red"))
        sdk.until("color", lambda value: value["content"] == "red", "恢复后没有收到变化", 25)
        eventually(lambda: self.nodes[1].get("/api/v1/services/instances", dict(self.scope, service="orders", availableOnly="true"))["items"],
                   "恢复后实例没有重新注册", 20)
        # 停机期间租约已经过期，但客户端看到的列表不能变空。
        counts = [len(items) for items in sdk.seen("orders")]
        self.assertNotIn(0, counts[counts.index(1):])

    def test_stalled_response(self):
        """节点只返回一半正文就停住时，到达请求超时后换一个节点，期间其他请求不受影响。"""
        stalled, healthy = Stub("half", stall=True), Stub("whole")
        for stub in (stalled, healthy):
            self.addCleanup(stub.stop)
        sdk = self.driver([stalled.url, healthy.url])
        started = time.monotonic()
        self.assertEqual(sdk.call("get", key="color")["content"], "whole")
        # 驱动程序把请求超时设为 2 秒。
        elapsed = time.monotonic() - started
        self.assertTrue(1.5 < elapsed < 5, f"没有在请求超时后切换节点，用时 {elapsed:.1f} 秒")
        started = time.monotonic()
        self.assertEqual(sdk.call("get", key="color")["content"], "whole")
        self.assertLess(time.monotonic() - started, 2)

    def test_snapshots(self):
        """Orbit 完全不可用时，重启后的应用用快照启动，恢复后更新。删除和失去权限后快照作废。"""
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        cache = Path(folder.name) / "orbit"
        node, url = self.nodes[0], self.nodes[0].base
        self.nodes[1].stop()
        for key, content in (("color", "机密-blue"), ("size", "机密-small"), ("gone", "机密-old")):
            node.call("PUT", CONFIGS, dict(self.scope, key=key, content=content))
        host = dict(self.scope, service="orders", port=8080, ephemeral=False)
        node.call("POST", INSTANCES, dict(host, ip="10.0.0.1"), status=201)
        created = node.call("POST", ACCOUNTS, dict(username="shop", kind="service", grants=[
            dict(self.scope, resource=resource, name="*", access="write") for resource in ("config", "service")]), token=ADMIN, status=201)

        def start(**options):
            return self.driver([url], **dict(dict(username="shop", password=created["token"], snapshotDir=str(cache)), **options))

        first = start()
        self.assertEqual(first.call("get", key="color")["content"], "机密-blue")
        self.assertEqual(first.call("get", key="gone")["content"], "机密-old")
        first.call("watch", "size", key="size")
        first.call("follow", "orders", service="orders")
        first.until("size", lambda value: value, "没有收到配置")
        first.until("orders", lambda items: len(items) == 1, "没有发现实例")
        eventually(lambda: len(list(cache.iterdir())) == 4, "没有保存全部快照")
        # 监听到的变化也会保存。
        node.call("PUT", CONFIGS, dict(self.scope, key="size", content="机密-large"))
        node.call("POST", INSTANCES, dict(host, ip="10.0.0.2"), status=201)
        first.until("size", lambda value: value["content"] == "机密-large", "没有收到变化")
        first.until("orders", lambda items: len(items) == 2, "没有发现第二个实例")
        # 发布和删除后，旧快照立即作废。
        first.call("delete", key="gone")
        first.stop()
        files = list(cache.iterdir())
        self.assertEqual(len(files), 3)
        self.assertEqual(cache.stat().st_mode & 0o777, 0o700)
        for file in files:
            self.assertRegex(file.name, r"^[0-9a-f]{64}\.orbit$")
            self.assertEqual(file.stat().st_mode & 0o777, 0o600)
            self.assertFalse(any(word.encode() in file.read_bytes() for word in ("机密", "10.0.0", "orders", "capturedAt")))

        node.stop()
        second = start()
        copy = second.call("get", key="color")
        self.assertEqual((copy["content"], copy["copied"]), ("机密-blue", True))
        self.assertEqual(second.call("get", key="gone")["status"], 0)
        self.assertEqual(len(second.call("discover", service="orders")), 2)
        self.assertEqual(second.call("discover", service="other")["status"], 0)
        second.call("watch", "size", key="size")
        second.call("follow", "orders", service="orders", grace=20)
        self.assertEqual(second.until("size", lambda value: value, "没有使用快照")["content"], "机密-large")
        second.until("orders", lambda items: len(items) == 2, "没有使用快照中的实例")
        # 其他密码不能读取，损坏的文件按不存在处理。
        self.assertEqual(start(password="x" * 40).call("get", key="color")["status"], 0)
        damaged = Path(folder.name) / "damaged"
        shutil.copytree(cache, damaged)
        for file in damaged.iterdir():
            file.write_bytes(file.read_bytes()[:-1] + b"?")
        self.assertEqual(start(snapshotDir=str(damaged)).call("get", key="color")["status"], 0)

        # 节点能连接却没有响应时，也不必等到订阅超时。
        with socket.create_server(("127.0.0.1", int(url.rsplit(":", 1)[1]))):
            stuck = start()
            stuck.call("watch", "size", key="size")
            stuck.call("follow", "orders", service="orders")
            stuck.until("size", lambda value: value, "没有及时使用配置快照", 8)
            stuck.until("orders", lambda items: len(items) == 2, "没有及时使用实例快照", 8)
            stuck.stop(crash=True)

        node.start(url=url)
        node.call("PUT", CONFIGS, dict(self.scope, key="size", content="机密-medium"))
        second.until("size", lambda value: value["content"] == "机密-medium", "恢复后没有收到变化", 25)
        self.assertEqual(second.call("get", key="color")["copied"], False)
        node.call("DELETE", INSTANCES, dict(host, ip="10.0.0.2"), token=ADMIN, status=204)
        node.call("DELETE", CONFIGS, dict(self.scope, key="size"), token=ADMIN, status=204)
        second.until("size", lambda value: value is None, "没有收到删除")
        # 停用账号后，全部内容都不能再从快照读取。
        node.call("PUT", f"{ACCOUNTS}/shop", dict(enabled=False, grants=created["account"]["grants"], version=created["account"]["version"]), token=ADMIN)
        second.wait(lambda: any(row.get("event") == "error" and row["name"] == "orders" for row in second.events), "停用后订阅没有结束", 20)
        self.assertEqual(second.call("get", key="color")["status"], 401)
        self.assertEqual(second.call("discover", service="orders")["status"], 401)
        self.assertEqual(list(cache.iterdir()), [])

    def test_freshness(self):
        """读取平时可以由节点内存响应。写入或收到通知后的 2 秒内要求当前内容，其他节点可能还没有发现这次变更。"""
        script = Script(dict(color="blue"), [("ping", {}), ("config", dict(namespaceId="n", group="g", key="color", revision=3)), 60])
        self.addCleanup(script.stop)
        sdk = self.driver([script.url])

        def declared():
            script.calls.clear()
            sdk.call("get", key="color")
            sdk.call("discover", service="orders")
            return [value for _, value in script.calls]

        recent, current = ["max-age=1"] * 2, [None] * 2
        self.assertEqual(declared(), recent)
        sdk.call("put", key="color", content="blue")
        self.assertEqual(script.calls[-1], ("PUT", None))
        self.assertEqual(declared(), current)
        time.sleep(2.1)
        self.assertEqual(declared(), recent)
        script.calls.clear()
        sdk.call("watch", "color", key="color")
        sdk.until("color", lambda value: value and value["content"] == "blue", "没有收到通知")
        self.assertEqual(script.calls, [(CONFIGS, None)])
        self.assertEqual(declared(), current)
        time.sleep(2.1)
        self.assertEqual(declared(), recent)

    def test_balancer(self):
        """通知来自一个节点，读取由另一个节点响应。后者的内存中还是旧版本时，也必须得到通知的版本，否则会一直停在旧版本。"""
        balancer = Split(*(node.base for node in self.nodes))
        self.addCleanup(balancer.stop)
        key = dict(self.scope, key="color")
        self.nodes[0].call("PUT", CONFIGS, dict(key, content="v0"))
        sdk = self.driver([balancer.url])
        sdk.call("watch", "color", key="color")
        sdk.until("color", lambda value: value and value["content"] == "v0", "没有收到配置")
        for number in range(1, 9):
            # 另一个应用一直在读取，第二个节点的内存中始终保留着这个配置。
            deadline = time.monotonic() + (2.3 if number % 4 == 0 else 0.2)
            while time.monotonic() < deadline:
                self.nodes[1].get(CONFIGS, key, headers={"Cache-Control": "max-age=1"})
                time.sleep(0.02)
            self.nodes[0].call("PUT", CONFIGS, dict(key, content=f"v{number}"))
            sdk.until("color", lambda value: value["content"] == f"v{number}", "停在了旧版本", 5)
        self.assertEqual([value["content"] for value in sdk.seen("color")], [f"v{number}" for number in range(9)])
        self.assertGreater(scrape(self.nodes[1])["orbit_read_cache_hits_total"], 20)

    def test_copies(self):
        """只有部分节点连不上数据库时使用当前内容，全部连不上时使用最新的副本。"""
        old, new, live, down, portal = Stub("old", 1000), Stub("new", 2000), Stub("live"), Stub("down", status=503), Stub(None)
        for stub in (old, new, live, down, portal):
            self.addCleanup(stub.stop)
        self.assertEqual(self.driver([old.url, down.url, live.url]).call("get", key="k")["content"], "live")
        value = self.driver([old.url, new.url, down.url]).call("get", key="k")
        self.assertEqual((value["content"], value["copied"]), ("new", True))
        self.assertEqual(self.driver([down.url]).call("get", key="k")["status"], 503)
        # 代理用 200 返回网页时，不能当作配置内容。
        self.assertEqual(self.driver([portal.url, live.url]).call("get", key="k")["content"], "live")
        self.assertEqual(self.driver([portal.url]).call("get", key="k")["status"], 0)
        starting = self.driver([old.url])
        starting.call("watch", "k", key="k")
        self.assertEqual(starting.until("k", lambda value: value, "启动时没有使用副本")["content"], "old")


def suite(language):
    case = type(language.capitalize() + "Tests", (SdkTests,), dict(language=language))
    return unittest.defaultTestLoader.loadTestsFromTestCase(case)


if __name__ == "__main__":
    chosen = [name for name in sys.argv[1:]] or [name for name in DRIVERS if (SDK / name).is_dir()]
    for name in chosen:
        if name in BUILDS:
            command, folder = BUILDS[name]
            subprocess.run(command, cwd=folder, check=True)
    # 每个用例独占一个集群和数据目录，可以同时运行。先运行耗时较长的注册和切换。
    tests = sorted((test for name in chosen for test in suite(name)), key=lambda test: test._testMethodName, reverse=True)

    def run(test):
        result = unittest.TestResult()
        started = time.monotonic()
        test.run(result)
        problems = result.failures + result.errors
        print(f"{'失败' if problems else '通过'} {type(test).__name__}.{test._testMethodName} {time.monotonic() - started:.1f} 秒", flush=True)
        return [f"{type(test).__name__}.{test._testMethodName}\n{text}" for _, text in problems]

    with ThreadPoolExecutor(int(os.environ.get("ORBIT_TEST_JOBS", "4"))) as pool:
        problems = [text for rows in pool.map(run, tests) for text in rows]
    print("\n".join(problems) or f"OK，{len(tests)} 个用例")
    BUILD.cleanup()
    sys.exit(bool(problems))
