"""启动三个真实节点，验证 SSE 推送、授权变化、跨节点目录、批量长轮询和断开清理。"""
from concurrent.futures import ThreadPoolExecutor
import json
import os
import random
import socket
from pathlib import Path
import sqlite3
import tempfile
import time
import unittest
import zlib
from urllib.parse import urlencode, urlsplit
from urllib.request import Request, ProxyHandler, build_opener

from cluster import ADMIN, Node, RUN, READER, WRITER, eventually
from orbit_http import API, SERVICES, CONFIGS, INSTANCES, WATCH, HEARTBEAT

DIRECTORY = API + "/subscriptions"
SERVICE = SERVICES + "/stream"
CONFIG = CONFIGS + "/stream"
RELEASES = CONFIGS + "/releases"
SCOPE = dict(namespaceId="stream-" + RUN, group="team")
CLIENT = dict(appId="shop-web", clientId="用户-01")


def connect(node, path, params, token=READER, **headers):
    """直接读取响应流，不能使用会等到 EOF 才开始解析的普通 JSON 客户端。"""
    request = Request(node.base + path + "?" + urlencode(params), headers={
        "Authorization": f"Bearer {token}", "Accept": "text/event-stream", **headers
    })
    response = build_opener(ProxyHandler({})).open(request, timeout=12)
    if response.headers.get_content_type() != "text/event-stream":
        response.close()
        raise AssertionError("预期 SSE 响应")
    return response


def scrape(node):
    request = Request(node.base + "/metrics", headers={"Authorization": f"Bearer {ADMIN}"})
    with build_opener(ProxyHandler({})).open(request, timeout=10) as response:
        return response.read().decode().splitlines()


def frame(stream):
    """读取一帧，返回事件类型和内容。"""
    header, data, blank = (stream.readline().decode() for _ in range(3))
    if not (header.startswith("event: ") and data.startswith("data: ") and blank == "\n"):
        raise AssertionError("缺少完整的 SSE 帧")
    return header[7:-1], json.loads(data[6:])


class Mirror:
    """按公开协议维护一份实例列表，并记录收到的事件类型。"""

    def __init__(self, stream):
        self.stream, self.items, self.kinds = stream, {}, []

    def follow(self, done):
        """持续应用事件，直到列表满足条件。"""
        deadline = time.monotonic() + 15
        while not self.items or not done(self.items):
            if time.monotonic() > deadline:
                raise AssertionError("列表没有收敛")
            kind, data = frame(self.stream)
            if kind == "ping":
                continue
            self.kinds.append(kind)
            if kind == "service":
                self.items = {self.address(item): item for item in data["items"]}
                continue
            if kind != "service-changes" or len(self.kinds) == 1:
                raise AssertionError("首个事件应为完整列表，之后只能是列表或增量")
            for item in data["removed"]:
                del self.items[self.address(item)]
            self.items.update({self.address(item): item for item in data["updated"]})
            if len(self.items) != data["total"]:
                raise AssertionError("增量与总数不符")

    @staticmethod
    def address(item):
        return item["zone"], item["ip"], item["port"]


class Family:
    """按公开协议维护一个模式匹配的全部服务或配置。"""

    def __init__(self, stream):
        self.stream, self.services, self.configs, self.ready = stream, {}, {}, False

    def step(self):
        """应用一个事件并返回其类型。"""
        kind, data = frame(self.stream)
        if kind == "service":
            self.services[data["service"]] = {Mirror.address(item): item for item in data["items"]}
        elif kind == "service-changes":
            items = self.services[data["service"]]
            for item in data["removed"]:
                del items[Mirror.address(item)]
            items.update({Mirror.address(item): item for item in data["updated"]})
            if len(items) != data["total"]:
                raise AssertionError("增量与总数不符")
        elif kind == "services":
            # 名称列表中的每个服务都须已经收到实例。
            self.services = {name: self.services[name] for name in data["names"]}
            self.ready = True
        elif kind == "configs":
            self.configs, self.ready = {item["key"]: item["revision"] for item in data["items"]}, True
        elif kind == "config":
            if data["deleted"]:
                del self.configs[data["key"]]
            else:
                self.configs[data["key"]] = data["revision"]
        return kind

    def follow(self, done, seconds=15):
        deadline = time.monotonic() + seconds
        while not (self.ready and done(self)):
            if time.monotonic() > deadline:
                raise AssertionError(f"没有收敛 {self.services or self.configs}")
            self.step()
        return self


def receive(stream, event):
    """强制检查第一帧和后续帧的类型及空行分隔，遇到心跳继续读取。"""
    for _ in range(4):
        header = stream.readline().decode().strip()
        line = stream.readline().decode().strip()
        if not line.startswith("data: ") or stream.readline().strip():
            raise AssertionError("缺少完整的 SSE 帧")
        if header == "event: " + event:
            return json.loads(line[6:])
        if header != "event: ping":
            raise AssertionError("错误的 SSE 事件类型 " + header)
    raise AssertionError("等待变更超时")


class Streams(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.work = tempfile.TemporaryDirectory()
        cls.addClassCleanup(cls.work.cleanup)
        cls.a = Node(cls.work.name, "stream-" + RUN, "a")
        cls.b = Node(cls.work.name, cls.a.cluster, "b")
        cls.other = Node(cls.work.name, "foreign-" + RUN, "foreign")
        for node in (cls.a, cls.b, cls.other):
            cls.addClassCleanup(node.stop)
            node.start()

    def test_service_changes_lease_and_cleanup(self):
        """本机和另一节点的提交都能改变现有连接。普通心跳、不可见的区域和其他集群不产生新视图。"""
        service = dict(SCOPE, service="orders")
        host = dict(service, ip="127.0.0.1", port=9080, zone="east")
        filters = dict(SCOPE, kind="service", name="orders", appId=CLIENT["appId"])
        self.a.get(DIRECTORY, filters, token=READER, status=403)
        self.b.get(DIRECTORY, dict(filters, kind="unknown"), status=400)
        self.b.get(SERVICE, dict(service, appId="Bad/App"), status=400)
        with connect(self.a, SERVICE, dict(service, **CLIENT, zones="east", availableOnly=True)) as stream:
            self.assertEqual(receive(stream, "service"), {"service": "orders", "items": [], "protected": False})
            page = self.b.get(DIRECTORY, filters)
            self.assertEqual(page["total"], 1)
            row = page["items"][0]
            self.assertEqual((row["nodeId"], row["actor"], row["clientId"], row["protocol"]),
                             (self.a.name, "reader", CLIENT["clientId"], "sse"))
            self.assertEqual(self.other.get(DIRECTORY, filters)["total"], 0)
            self.assertEqual(self.b.get(DIRECTORY, dict(filters, name="Orders"))["total"], 0)
            self.other.call("POST", INSTANCES, host, status=201)
            self.b.call("POST", INSTANCES, dict(host, zone="west", ephemeral=False), status=201)
            self.b.call("POST", INSTANCES, host, status=201)
            online = receive(stream, "service")["items"]
            self.assertEqual([h["zone"] for h in online], ["east"])
            self.a.call("POST", HEARTBEAT, host)
            self.assertEqual(receive(stream, "service")["items"], [])
            # 健康超时后续约恢复。使用持久实例重新登记，以免慢测试主机错过有限的临时租约窗口。
            self.a.call("POST", INSTANCES, dict(host, port=9081, ephemeral=False), status=201)
            self.assertEqual([h["port"] for h in receive(stream, "service")["items"]], [9081])
            self.a.call("PATCH", INSTANCES, dict(host, port=9081, enabled=False))
            self.assertEqual(receive(stream, "service")["items"], [])
            self.assertEqual(receive(stream, "ping"), {})
            self.assertGreater(self.b.get(DIRECTORY, filters)["items"][0]["lastSeen"], row["lastSeen"])
        eventually(lambda: self.b.get(DIRECTORY, filters)["total"] == 0, "断开后订阅者未释放")

    def test_incremental_updates_match_full_list(self):
        """只推送变化的订阅者，与每次接收完整列表的订阅者得到相同的结果，任何筛选条件下都是如此。"""
        service = dict(SCOPE, service="fleet")
        self.a.get(SERVICE, dict(service, incremental="maybe"), status=400)

        def host(number, **values):
            return dict(service, ip=f"10.0.0.{number}", port=80, zone="west" if number % 3 else "east", ephemeral=False, **values)

        for number in range(1, 31):
            self.a.call("POST", INSTANCES, host(number), status=201)
        picks = random.Random(7)
        with ThreadPoolExecutor(max_workers=6) as pool:
            streams = [connect(node, SERVICE, dict(service, incremental=incremental, **filters))
                       for node, filters in ((self.a, {}), (self.b, dict(availableOnly=True)), (self.a, dict(zones="west,east", availableOnly=True)))
                       for incremental in (True, False)]
            try:
                mirrors = [Mirror(stream) for stream in streams]
                work = [pool.submit(mirror.follow, lambda items: ("west", "10.0.9.9", 80) in items) for mirror in mirrors]
                alive = set(range(1, 31))
                for step in range(40):
                    number, node = picks.choice(sorted(alive)), picks.choice((self.a, self.b))
                    action = picks.randrange(4)
                    if action == 0 and len(alive) > 20:
                        alive.discard(number)
                        node.call("DELETE", INSTANCES + "?" + urlencode(host(number)), status=204)
                    elif action == 1:
                        alive.add(100 + step)
                        node.call("POST", INSTANCES, host(100 + step), status=201)
                    else:
                        node.call("PATCH", INSTANCES, host(number, weight=step + 1, enabled=picks.random() < 0.6))
                self.a.call("POST", INSTANCES, dict(host(1), ip="10.0.9.9", zone="west"), status=201)
                for future in work:
                    future.result(timeout=20)
            finally:
                for stream in streams:
                    stream.close()
        for changes, full in zip(mirrors[::2], mirrors[1::2]):
            self.assertEqual(changes.items, full.items)
            self.assertEqual(changes.kinds[0], "service")
            self.assertIn("service-changes", changes.kinds)
            self.assertEqual(set(full.kinds), {"service"})
        self.assertEqual(len(mirrors[0].items), len(alive) + 1)
        self.assertLess(len(mirrors[2].items), len(alive) + 1)

    def test_service_pattern(self):
        """按模式订阅能发现之后才出现的服务，服务消失时一并通知，且与逐个订阅得到相同的列表。"""
        def host(name, number=1, **values):
            return dict(SCOPE, service=name, ip=f"10.3.0.{number}", port=80, ephemeral=False, **values)

        def drop(name, number=1):
            self.b.call("DELETE", INSTANCES + "?" + urlencode(host(name, number)), status=204)

        for params in (dict(pattern="pay_*", service="pay_a"), dict(pattern="pay_a"), dict(pattern=""), {}):
            self.a.get(SERVICE, dict(SCOPE, **params), status=400)
        # 下划线不是通配符，名称区分大小写。
        for name in ("pay_api", "pay-api", "PAY_API", "pay_web"):
            self.b.call("POST", INSTANCES, host(name), status=201)
        params = dict(SCOPE, pattern="pay_*", incremental=True, **CLIENT)
        with connect(self.a, SERVICE, params) as stream, connect(self.b, SERVICE, dict(SCOPE, pattern="*_*b")) as other:
            family = Family(stream)
            self.assertEqual([family.step() for _ in range(3)], ["service", "service", "services"])
            self.assertEqual(sorted(family.services), ["pay_api", "pay_web"])
            self.assertEqual(sorted(Family(other).follow(lambda _: True).services), ["pay_web"])

            page = self.b.get(DIRECTORY, dict(SCOPE, kind="service", name="pay_new"))
            self.assertEqual([(row["kind"], row["name"], row["pattern"]) for row in page["items"]], [("service", "pay_*", True)])
            self.assertEqual(self.b.get(DIRECTORY, dict(SCOPE, kind="service"))["total"], 2)
            self.assertEqual(self.b.get(DIRECTORY, dict(SCOPE, kind="config"))["total"], 0)
            self.assertEqual(self.b.get(DIRECTORY, dict(SCOPE, name="pay-api"))["total"], 0)

            self.b.call("POST", INSTANCES, host("other"), status=201)
            self.b.call("POST", INSTANCES, host("pay_new", weight=3), status=201)
            family.follow(lambda f: "pay_new" in f.services)
            self.assertEqual(sorted(family.services), ["pay_api", "pay_new", "pay_web"])
            self.a.call("PATCH", INSTANCES, host("pay_new", weight=7))
            family.follow(lambda f: [item["weight"] for item in f.services["pay_new"].values()] == [7])
            drop("pay_new")
            family.follow(lambda f: "pay_new" not in f.services)

            picks = random.Random(11)
            alive = {("pay_api", 1), ("pay_web", 1)}
            for number in range(2, 40):
                name = f"pay_{picks.randrange(6)}"
                if picks.random() < 0.3:
                    gone = picks.choice(sorted(alive))
                    alive.discard(gone)
                    drop(*gone)
                self.b.call("POST", INSTANCES, host(name, number, enabled=picks.random() < 0.7), status=201)
                alive.add((name, number))
            expected = {name: {number for current, number in alive if current == name} for name, _ in alive}
            family.follow(lambda f: {name: {int(key[1].rsplit(".", 1)[1]) for key in items}
                                     for name, items in f.services.items()} == expected)
            for name, items in family.services.items():
                with connect(self.b, SERVICE, dict(SCOPE, service=name)) as exact:
                    single = Mirror(exact)
                    single.follow(lambda _: True)
                    self.assertEqual(items, single.items)
        eventually(lambda: self.a.get(DIRECTORY, dict(SCOPE, appId=CLIENT["appId"]))["total"] == 0, "断开后订阅者未释放")

    def test_service_pattern_follows_lease_expiry(self):
        """没有注销的服务随租约到期消失，仍在续约的服务不受影响。"""
        kept, lost = (dict(SCOPE, service="lease." + name, ip="10.4.0.1", port=80) for name in ("kept", "lost"))
        for item in (kept, lost):
            self.a.call("POST", INSTANCES, item, status=201)
        with connect(self.b, SERVICE, dict(SCOPE, pattern="lease.*", incremental=True)) as stream, ThreadPoolExecutor(1) as pool:
            family = Family(stream)
            work = pool.submit(family.follow, lambda f: "lease.lost" not in f.services, 60)
            while not work.done():
                self.a.call("POST", HEARTBEAT, kept)
                time.sleep(0.3)
            work.result()
            self.assertEqual([list(items.values())[0]["healthy"] for items in family.services.values()], [True])

    def test_config_pattern(self):
        """按模式监听能收到新建的配置，之后的修改、灰度和删除逐个通知，不含正文。"""
        scope = dict(SCOPE, group="pattern")

        def put(name, **values):
            return self.b.call("PUT", CONFIGS, dict(scope, key=name, content="secret-body", **values))["revision"]

        self.a.get(CONFIG, dict(scope, pattern="app-*", key="app-a"), status=400)
        self.a.get(CONFIG, dict(scope, pattern="app"), status=400)
        first = put("app-db.json")
        put("App-db.json")
        put("app-db.yaml")
        with connect(self.a, CONFIG, dict(scope, pattern="app-*.json", labels="region=hz")) as stream, \
                connect(self.a, CONFIG, dict(scope, pattern="app-*.json", labels="region=bj")) as stable:
            self.assertEqual(receive(stream, "configs"), dict(scope, items=[dict(key="app-db.json", revision=first)]))
            receive(stable, "configs")
            self.assertEqual(self.b.get(DIRECTORY, dict(scope, kind="config", name="app-new.json"))["total"], 2)
            put("app-other.yaml")
            created = put("app-new.json")
            for item in (stream, stable):
                self.assertEqual(receive(item, "config"), dict(scope, key="app-new.json", revision=created, deleted=False))
            draft = self.b.call("POST", RELEASES, dict(scope, key="app-db.json", content="canary", expectedRevision=first,
                                                       targets=dict(labels=dict(region=["hz"]))), token=WRITER)
            self.b.call("POST", f"{RELEASES}/{draft['id']}/approve?" + urlencode(dict(namespaceId=scope["namespaceId"])))
            canary = receive(stream, "config")
            self.assertEqual(canary["key"], "app-db.json")
            self.assertNotEqual(canary["revision"], first)
            self.b.call("DELETE", CONFIGS, dict(scope, key="app-new.json"), status=204)
            for item in (stream, stable):
                self.assertEqual(receive(item, "config"), dict(scope, key="app-new.json", revision=0, deleted=True))

    def test_pattern_respects_permissions(self):
        """按模式订阅只看到获准的名称。权限增加或减少后，已有连接随之更新，全部撤销时关闭。"""
        def grant(resource, name, access="read"):
            return dict(SCOPE, resource=resource, name=name, access=access)

        for name in ("acl.a", "acl.b", "acl.c"):
            self.a.call("POST", INSTANCES, dict(SCOPE, service=name, ip="10.5.0.1", port=80, ephemeral=False), status=201)
            self.a.call("PUT", CONFIGS, dict(SCOPE, key=name, content=name))
        issued = self.a.call("POST", API + "/accounts", dict(username="pattern-reader", kind="service", grants=[
            grant("service", "acl.a"), grant("config", "acl.a"), grant("config", "acl.b", "metadata")]), status=201)
        token = issued["token"]
        for path in (SERVICE, CONFIG):
            self.b.get(path, dict(SCOPE, group="elsewhere", pattern="*"), token=token, status=403)
        with connect(self.b, SERVICE, dict(SCOPE, pattern="acl.*"), token) as hosts, \
                connect(self.b, CONFIG, dict(SCOPE, pattern="*"), token) as keys:
            services, configs = Family(hosts), Family(keys)
            self.assertEqual(list(services.follow(lambda _: True).services), ["acl.a"])
            # 元数据权限不包含正文，因此不能得知版本变化。
            self.assertEqual(list(configs.follow(lambda _: True).configs), ["acl.a"])
            account = self.a.call("PUT", API + "/accounts/pattern-reader", dict(version=issued["account"]["version"], enabled=True,
                grants=[grant("service", "acl.b"), grant("service", "acl.c"), grant("config", "acl.c")]))
            self.assertEqual(sorted(services.follow(lambda f: "acl.a" not in f.services).services), ["acl.b", "acl.c"])
            self.assertEqual(sorted(configs.follow(lambda f: "acl.a" not in f.configs and f.configs).configs), ["acl.c"])
            self.a.call("PUT", API + "/accounts/pattern-reader", dict(version=account["version"], enabled=True,
                grants=[grant("service", "acl.b"), grant("config", "acl.c", "metadata")]))
            self.assertEqual(list(services.follow(lambda f: "acl.c" not in f.services).services), ["acl.b"])
            # 只剩元数据权限时不能继续监听。
            self.assertEqual(receive(keys, "denied"), {})
            self.assertEqual(keys.readline(), b"")

    def test_compressed_stream(self):
        """声明支持 gzip 的订阅者收到压缩内容，每个事件到达后立即可读。其他订阅者不受影响。"""
        service = dict(SCOPE, service="packed")
        for number in range(1, 61):
            self.a.call("POST", INSTANCES, dict(service, ip=f"10.1.0.{number}", port=80, ephemeral=False,
                                                metadata={"version": "1.4.2", "owner": "测试"}), status=201)
        gzip = {"Accept-Encoding": "br, gzip"}
        with connect(self.a, SERVICE, dict(service, incremental=True)) as plain, \
                connect(self.a, SERVICE, dict(service, incremental=True), **gzip) as packed, \
                connect(self.a, SERVICE, service, **{"Accept-Encoding": "gzip;q=0, identity"}) as refused, \
                connect(self.a, CONFIG, dict(SCOPE, key="packed"), **gzip) as config:
            self.assertEqual([stream.headers.get("Content-Encoding") for stream in (plain, packed, refused, config)],
                             [None, "gzip", None, None])
            self.assertEqual([stream.headers.get("Vary") for stream in (plain, packed)], ["Accept-Encoding"] * 2)
            unpack, received, text = zlib.decompressobj(31), 0, b""

            def event(kind):
                """读到指定类型的完整事件为止，不等后面的数据。"""
                nonlocal received, text
                while True:
                    while b"\n\n" not in text:
                        chunk = packed.read1(65536)
                        self.assertTrue(chunk, "连接意外结束")
                        received += len(chunk)
                        text += unpack.decompress(chunk)
                    current, text = text.split(b"\n\n", 1)
                    name, data = current.decode().split("\n")
                    if name == "event: " + kind:
                        return json.loads(data[6:])
                    self.assertEqual(name, "event: ping")

            full = receive(plain, "service")
            self.assertEqual(event("service"), full)
            self.assertEqual(receive(refused, "service"), full)
            self.assertEqual(len(full["items"]), 60)
            self.assertLess(received * 3, len(json.dumps(full)))
            self.a.call("PATCH", INSTANCES, dict(service, ip="10.1.0.7", port=80, weight=9))
            self.assertEqual(event("service-changes"), receive(plain, "service-changes"))
            self.assertEqual(event("ping"), {})

    def test_concurrent_config_observers(self):
        """两个连接在同一节点观察同一个键，一个断开不影响另一个。推送不得泄漏正文。"""
        key = dict(SCOPE, key="结算.yaml")
        with connect(self.b, CONFIG, dict(key, **CLIENT)) as first:
            self.assertEqual(receive(first, "config"), dict(key, revision=0, deleted=True))
            with connect(self.b, CONFIG, dict(key, **CLIENT)) as second:
                self.assertEqual(receive(second, "config")["revision"], 0)
                page = self.a.get(DIRECTORY, dict(SCOPE, kind="config", pageSize=1))
                self.assertEqual((page["total"], len(page["items"])), (2, 1))
                next_page = self.a.get(DIRECTORY, dict(SCOPE, kind="config", pageSize=1, page=2))
                self.assertNotEqual(page["items"][0]["id"], next_page["items"][0]["id"])
                revision = self.a.call("PUT", CONFIGS, dict(key, content="timeout: 200"))["revision"]
                for stream in (first, second):
                    self.assertEqual(receive(stream, "config"), dict(key, revision=revision, deleted=False))
            self.b.call("DELETE", CONFIGS, key, status=204)
            self.assertEqual(receive(first, "config"), dict(key, revision=0, deleted=True))
        eventually(lambda: self.a.get(DIRECTORY, SCOPE)["total"] == 0, "监听者未移除")

    def test_revision_of_each_watcher(self):
        """管理员可以看到每个客户端收到的修订号，区分已经更新、正在灰度和还没有更新的客户端。"""
        key = dict(SCOPE, key="rollout.json")
        filters = dict(SCOPE, kind="config", name="rollout.json")

        def put(content, expected):
            return self.a.call("PUT", CONFIGS, dict(key, content=content, expectedRevision=expected))["revision"]

        def watchers():
            return {row["clientId"]: (row["revision"], row["state"]) for row in self.b.get(DIRECTORY, filters)["items"]}

        def expect(rows, latest, versions):
            eventually(lambda: watchers() == rows, "目录中的修订号没有更新", timeout=15)
            page = self.b.get(DIRECTORY, dict(filters, pageSize=1))
            self.assertEqual(page["latest"], latest)
            self.assertEqual({(item["revision"], item["clients"], item["state"]) for item in page["versions"]}, versions)

        with connect(self.a, CONFIG, dict(key, clientId="hz-1", appId="shop", labels="region=hz")) as hz, \
                connect(self.b, CONFIG, dict(key, clientId="bj-1", appId="shop", labels="region=bj")) as bj, \
                connect(self.b, CONFIG, dict(SCOPE, clientId="all-1", appId="shop", pattern="rollout*")) as pattern:
            for stream in (hz, bj):
                self.assertEqual(receive(stream, "config")["revision"], 0)
            receive(pattern, "configs")
            # 按模式监听的客户端不对应单个配置，不显示修订号。
            expect({"hz-1": (0, "current"), "bj-1": (0, "current"), "all-1": (None, None)}, 0, {(0, 2, "current"), (None, 1, None)})
            first = put("{}", 0)
            expect({"hz-1": (first, "current"), "bj-1": (first, "current"), "all-1": (None, None)}, first,
                   {(first, 2, "current"), (None, 1, None)})

            # 长轮询显示客户端自己说明的修订号，等待期间发布的新版本随即返回，目录中的记录随请求结束移除。
            with ThreadPoolExecutor(1) as pool:
                held = pool.submit(self.a.call, "POST", WATCH, dict(
                    timeoutMs=20000, clientId="poll-1", appId="shop", items=[dict(key, revision=first), dict(SCOPE, key="absent.json", revision=0)]))
                eventually(lambda: watchers().get("poll-1") == (first, "current"), "长轮询没有登记修订号")
                draft = self.a.call("POST", RELEASES, dict(key, content='{"a":1}', expectedRevision=first,
                                                          targets=dict(labels=dict(region=["hz"]))), token=WRITER)
                decide = lambda action: self.a.call("POST", f"{RELEASES}/{draft['id']}/{action}?" + urlencode(dict(namespaceId=SCOPE["namespaceId"])))
                decide("approve")
                while (canary := receive(hz, "config")["revision"]) <= first:
                    pass
                expect({"hz-1": (canary, "canary"), "bj-1": (first, "current"), "all-1": (None, None), "poll-1": (first, "current")}, first,
                       {(canary, 1, "canary"), (first, 2, "current"), (None, 1, None)})
                # 全量发布后，原来停留在正式版的客户端也收到新的修订号。
                decide("promote")
                second = self.a.get(CONFIGS, key)["revision"]
                self.assertNotIn(second, (first, canary))
                held.result()
            expect({"hz-1": (second, "current"), "bj-1": (second, "current"), "all-1": (None, None)}, second,
                   {(second, 2, "current"), (None, 1, None)})

        # 其他查询不汇总，服务订阅没有修订号。
        with connect(self.a, SERVICE, dict(SCOPE, service="rollout", clientId="svc-1")) as stream:
            receive(stream, "service")
            page = self.b.get(DIRECTORY, dict(SCOPE, kind="service", name="rollout"))
            self.assertEqual((page["items"][0]["revision"], page["items"][0]["state"], page["versions"], page["latest"]),
                             (None, None, None, None))

    def test_push_metrics(self):
        """记录推送次数、失败和从提交到写出的时间。其他节点提交的变更同样计入，心跳和首次内容不计入延迟。"""
        def metrics(node):
            return {name: float(value) for name, value in (line.split() for line in scrape(node) if not line.startswith("#"))}

        def change(name, before, after):
            return after[name] - before.get(name, 0)

        node = Node(self.work.name, "push-" + RUN, "push-a")
        peer = Node(self.work.name, node.cluster, "push-b")
        for item in (node, peer):
            self.addCleanup(item.stop)
            item.start()
        start = metrics(node)
        self.assertEqual({v for k, v in start.items() if k.startswith("orbit_push")}, {0})
        key = dict(SCOPE, key="limits")
        # 列表超过连接两端的缓冲区。这个客户端从不读取，10 秒后视为没有送达。
        metadata = {f"note-{i}": "x" * 1000 for i in range(8)}
        for batch in range(12):
            hosts = [dict(SCOPE, service="large", ip="127.0.0.1", port=9000 + batch * 100 + i, ephemeral=False, metadata=metadata)
                     for i in range(100)]
            peer.call("POST", INSTANCES + "/batch", dict(action="register", items=hosts))
        stuck = socket.socket()
        self.addCleanup(stuck.close)
        stuck.setsockopt(socket.SOL_SOCKET, socket.SO_RCVBUF, 4096)
        address = urlsplit(node.base)
        stuck.connect((address.hostname, address.port))
        stuck.sendall(f"GET {SERVICE}?{urlencode(dict(SCOPE, service='large'))} HTTP/1.1\r\nHost: {address.netloc}\r\n"
                      f"Authorization: Bearer {READER}\r\n\r\n".encode())
        with connect(node, CONFIG, key) as config, connect(node, SERVICE, dict(SCOPE, service="orders")) as service:
            receive(config, "config")
            receive(service, "service")
            opened = metrics(node)
            self.assertEqual(opened['orbit_push_connections{kind="config"}'], 1)
            self.assertEqual(opened['orbit_push_connections{kind="service"}'], 2)
            self.assertEqual(opened['orbit_pushes_total{kind="config"}'], 1)
            self.assertEqual(opened['orbit_push_seconds_count{kind="config"}'], 0)
            peer.call("PUT", CONFIGS, dict(key, content="v1"))
            receive(config, "config")
            peer.call("POST", INSTANCES, dict(SCOPE, service="orders", ip="127.0.0.1", port=9100, ephemeral=False), status=201)
            receive(service, "service")
            with ThreadPoolExecutor(1) as pool:
                watch = pool.submit(node.call, "POST", WATCH, dict(timeoutMs=8000, items=[dict(key, revision=self.revision(node, key))]))
                time.sleep(0.5)
                peer.call("PUT", CONFIGS, dict(key, content="v2"))
                self.assertEqual(len(watch.result()["changes"]), 1)
            receive(config, "config")
            pushed = metrics(node)
            # 配置有两次流式推送和一次长轮询，服务有一次。
            for kind, count in (("config", 3), ("service", 1)):
                self.assertEqual(change(f'orbit_pushes_total{{kind="{kind}"}}', opened, pushed), count)
                self.assertEqual(pushed[f'orbit_push_seconds_count{{kind="{kind}"}}'], count)
                self.assertEqual(pushed[f'orbit_push_seconds_bucket{{kind="{kind}",le="+Inf"}}'], count)
                self.assertTrue(0 < pushed[f'orbit_push_seconds_sum{{kind="{kind}"}}'] < 2 * count, pushed)
            self.assertGreater(pushed['orbit_push_bytes_total{kind="service"}'], 0)
            self.assertEqual(metrics(peer)['orbit_pushes_total{kind="config"}'], 0)
            time.sleep(5.5)
            self.assertEqual(metrics(node)['orbit_pushes_total{kind="config"}'], pushed['orbit_pushes_total{kind="config"}'])
            eventually(lambda: metrics(node)['orbit_push_failures_total{kind="service"}'] == 1, "没有记录未送达的推送", 10)
        # 正常断开不算失败。
        eventually(lambda: metrics(node)['orbit_push_connections{kind="config"}'] == 0, "连接数没有减少")
        eventually(lambda: metrics(node)['orbit_push_connections{kind="service"}'] == 0, "连接数没有减少")
        self.assertEqual(metrics(node)['orbit_push_failures_total{kind="config"}'], 0)

    @staticmethod
    def revision(node, key):
        return node.get(CONFIGS, key)["revision"]

    def test_idle_streams_share_database_reads(self):
        """空闲订阅共用一次变更检查，数据库事务数不随连接和目标数量增长。"""
        def reads():
            return next(float(line.split()[1]) for line in scrape(self.a) if line.startswith("orbit_database_seconds_count"))

        streams = []
        try:
            for i in range(40):
                streams.append(connect(self.a, SERVICE, dict(SCOPE, service=f"idle-{i}")))
                receive(streams[-1], "service")
            time.sleep(0.5)
            before = reads()
            time.sleep(4)
            # 每秒 2.5 轮检查，另有节点续约。每个目标独立轮询时至少为 160 次。
            self.assertLess(reads() - before, 40)
            self.b.call("POST", INSTANCES, dict(SCOPE, service="idle-39", ip="127.0.0.1", port=9100, ephemeral=False), status=201)
            self.assertEqual(len(receive(streams[-1], "service")["items"]), 1)
        finally:
            for stream in streams:
                stream.close()

    def test_idle_connection_closes_after_revocation(self):
        """没有数据推送时，心跳成批核对账号版本。被撤销的连接关闭，同批的其他账号不受影响。"""
        grants = [dict(SCOPE, resource="config", name="quiet", access="read")]
        issued = [self.a.call("POST", API + "/accounts", dict(username=name, kind="service", grants=grants), status=201)
                  for name in ("idle-kept", "idle-revoked")]
        key = dict(SCOPE, key="quiet")
        with connect(self.a, CONFIG, key, issued[0]["token"]) as kept, connect(self.a, CONFIG, key, issued[1]["token"]) as revoked:
            for stream in (kept, revoked):
                self.assertEqual(receive(stream, "config")["revision"], 0)
                self.assertEqual(receive(stream, "ping"), {})
            self.b.call("POST", API + "/accounts/idle-revoked/revoke", dict(version=issued[1]["account"]["version"]))
            self.assertEqual(receive(revoked, "denied"), {})
            self.assertEqual(revoked.readline(), b"")
            self.assertEqual(receive(kept, "ping"), {})

    def test_authorization_rechecked_before_push(self):
        """动态账号只能监听获准的键。撤销后，在下一次提交或心跳时关闭连接。"""
        grants = [dict(SCOPE, resource="config", name="flag", access="read")]
        issued = self.b.call("POST", API + "/accounts", dict(username="robot", kind="service", grants=grants), status=201)
        token = issued["token"]
        self.a.get(CONFIG, dict(SCOPE, key="other"), token=token, status=403)
        key = dict(SCOPE, key="flag")
        with connect(self.a, CONFIG, key, token) as stream:
            self.assertEqual(receive(stream, "config")["revision"], 0)
            self.b.call("POST", API + "/accounts/robot/revoke", dict(version=issued["account"]["version"]))
            self.a.call("PUT", CONFIGS, dict(key, content="new"))
            self.assertEqual(receive(stream, "denied"), {})
            self.assertEqual(stream.readline(), b"")
        self.a.get(CONFIG, key, token=token, status=401)

    def test_legacy_watch_appears_once_per_key(self):
        """旧的批量长轮询保留原有返回格式，仅在真正等待期间登记。"""
        key = dict(SCOPE, key="watch")
        filters = dict(SCOPE, kind="config", appId=CLIENT["appId"])
        pending = dict(CLIENT, items=[key, key, dict(key, key="second")], timeoutMs=8000)
        with ThreadPoolExecutor(max_workers=1) as pool:
            work = pool.submit(self.a.call, "POST", WATCH, pending, token=READER)
            eventually(lambda: self.b.get(DIRECTORY, filters)["total"] == 2, "未登记批量监听")
            page = self.b.get(DIRECTORY, filters)
            self.assertEqual({i["protocol"] for i in page["items"]}, {"watch"})
            self.b.call("PUT", CONFIGS, dict(key, content="published"))
            self.assertEqual(work.result(timeout=10)["changes"][0]["key"], key["key"])
        self.assertEqual(self.b.get(DIRECTORY, filters)["total"], 0)

    @unittest.skipIf(os.environ.get("ORBIT_TEST_PROVIDER"), "直接调节时钟只使用临时 SQLite")
    def test_lease_age_hides_crashed_client(self):
        """模拟进程崩溃后没有执行清理的租约，查询在物理清理之前就应隐藏过期记录。"""
        service = dict(SCOPE, service="offline")
        with connect(self.a, SERVICE, service) as stream:
            receive(stream, "service")
            with sqlite3.connect(Path(self.work.name) / "orbit.db") as db:
                db.execute("UPDATE orbit_streams SET last_seen=0 WHERE resource_name='offline'")
            self.assertEqual(self.b.get(DIRECTORY, dict(SCOPE, name="offline"))["total"], 0)


if __name__ == "__main__":
    unittest.main(verbosity=2)
