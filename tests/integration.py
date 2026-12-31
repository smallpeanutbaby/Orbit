"""Orbit 本地黑盒测试。运行 python3 tests/integration.py，依赖 .NET 10 SDK。"""

import os
from pathlib import Path
import socket
import sqlite3
import subprocess
import tempfile
import time
import unittest
from concurrent.futures import ThreadPoolExecutor, TimeoutError
from urllib.error import URLError
from urllib.request import build_opener, ProxyHandler

from orbit_http import (
    API, CONFIGS, DISCOVERY, HEARTBEAT, HISTORY, INSTANCES, OVERVIEW, SERVICES, WATCH,
    admin_account, request,
)


PROJECT = Path(__file__).resolve().parents[1] / "src" / "Orbit"
DOTNET = os.environ.get("DOTNET", "dotnet")
LOCAL = build_opener(ProxyHandler({}))


class ApiTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        if os.environ.get("ORBIT_TEST_BUILT") != "1":
            subprocess.run([DOTNET, "build", "-m:1", "-c", "Release"], cwd=PROJECT, check=True)

    def setUp(self):
        # 每个用例独立启动服务，端口和数据目录都不触及用户的日常实例。
        self.data = tempfile.TemporaryDirectory()
        self.addCleanup(self.data.cleanup)
        self.log = tempfile.TemporaryFile()
        self.addCleanup(self.log.close)
        self.proc = None
        self.addCleanup(self.stop)
        self.start()

    # 缩短临时租期以便测试，只使用分配给当前用例的目录。不设置密码，用服务端自动生成的管理员密码访问。
    def start(self):
        with socket.socket() as sock:
            sock.bind(("127.0.0.1", 0))
            self.base = f"http://127.0.0.1:{sock.getsockname()[1]}"
        base = {k: v for k, v in os.environ.items() if not k.lower().startswith("orbit__")}
        env = dict(base, ASPNETCORE_URLS=self.base,
                   Orbit__DataDirectory=self.data.name,
                   Orbit__UnhealthyAfterMs="1200", Orbit__ExpireAfterMs="2800")
        self.proc = subprocess.Popen(
            [DOTNET, "bin/Release/net10.0/Orbit.dll"], cwd=PROJECT, env=env,
            stdout=self.log, stderr=subprocess.STDOUT)
        deadline = time.monotonic() + 20
        while self.proc.poll() is None and time.monotonic() < deadline:
            try:
                with LOCAL.open(self.base + "/health", timeout=1) as response:
                    if response.status == 200:
                        self.admin = admin_account(self.data.name)
                        return
            except (URLError, OSError):
                pass
            time.sleep(0.05)
        self.stop()
        self.log.seek(0)
        self.fail("服务未就绪\n" + self.log.read().decode("utf-8", errors="replace"))

    # 优先等待正常退出，超时后再强制回收测试进程。
    def stop(self):
        if self.proc is not None and self.proc.poll() is None:
            self.proc.terminate()
            try:
                self.proc.wait(timeout=5)
            except subprocess.TimeoutExpired:
                self.proc.kill()
                self.proc.wait()

    def call(self, method, path, values=None, **options):
        return request(self.base, method, path, values, **{"account": self.admin, **options})

    def hosts(self, **values):
        return self.call("GET", DISCOVERY, values)["items"]

    def history(self, key):
        return self.call("GET", HISTORY, key)["items"]

    # 覆盖端点校验、部分更新、元数据、分页和分组隔离。
    def test_registry(self):
        service = dict(namespaceId="dev", group="shop", service="orders")
        key = dict(service, ip="127.0.0.1", port=8081, zone="east")
        self.call("POST", INSTANCES, dict(key, port=0), status=400, code="invalid_request")
        self.call("PATCH", INSTANCES, dict(key, weight=2), status=404, code="instance_not_found")
        created = self.call("POST", INSTANCES, dict(key, ephemeral=False), status=201)
        self.assertEqual({field: created[field] for field in key}, key)
        self.assertFalse(created["ephemeral"])
        self.assertTrue(created["stateTag"])
        edited = self.call("PATCH", INSTANCES, dict(key, weight=2.5, metadata={"分区": "A + & %"}))
        detail = self.call("GET", INSTANCES, key)
        self.assertEqual(edited, detail)
        self.assertEqual(detail["weight"], 2.5)
        self.assertEqual(detail["metadata"], {"分区": "A + & %"})
        self.assertNotEqual(detail["stateTag"], created["stateTag"])
        self.assertEqual(self.hosts(**service, zones="east"), [detail])
        self.assertEqual(self.hosts(**service, zones="west"), [])
        self.assertEqual(self.hosts(**dict(service, namespaceId="prod")), [])
        self.assertEqual(self.hosts(**dict(service, group="other")), [])
        page = dict(namespaceId="dev", group="shop", page=1, pageSize=10)
        self.assertEqual(self.call("GET", SERVICES, page), {"total": 1, "items": ["orders"]})
        self.assertEqual(self.call("GET", SERVICES, dict(page, page=2)), {"total": 1, "items": []})
        self.call("GET", SERVICES, dict(page, pageSize=1001), status=400, code="invalid_request")
        self.call("DELETE", INSTANCES, key, status=204)
        self.call("GET", INSTANCES, key, status=404)
        self.assertEqual(self.hosts(**service), [])

    # 验证请求类型、JSON 结构和基础字段，失败的请求不能留下业务数据。
    def test_json_validation(self):
        key = dict(service="validate", ip="127.0.0.1", port=8010)
        self.call("POST", INSTANCES, raw=b"{", status=400, code="invalid_request")
        self.call("POST", INSTANCES, key, headers={"Content-Type": "text/plain"}, status=415, code="unsupported_media_type")
        for bad in (dict(service="测" * 201), dict(weight=-1), dict(weight=10001),
                    dict(metadata={"invalid": 12}), dict(metadata=["a"])):
            with self.subTest(field=next(iter(bad))):
                self.call("POST", INSTANCES, dict(key, **bad), status=400)
        # 4000 个汉字约占 12 KiB，转义后会超过 16 KiB。按实际 UTF-8 字节数校验并核对回读结果。
        accepted = {"标签": "测" * 4000}
        created = self.call("POST", INSTANCES, dict(key, metadata=accepted), status=201)
        self.assertEqual(created["metadata"], accepted)
        self.assertEqual(self.call("GET", INSTANCES, key)["metadata"], accepted)
        self.call("DELETE", INSTANCES, key, status=204)
        # 5500 个汉字本身已超过 16 KiB。拒绝请求后，实例和配置都不应存在。
        self.call("POST", INSTANCES, dict(key, metadata={"标签": "测" * 5500}), status=413, code="metadata_too_large")
        self.call("PUT", CONFIGS, dict(key="oversize", content="测" * 88000), status=413, code="config_too_large")
        self.call("GET", CONFIGS, {"key": "oversize"}, status=404, code="config_not_found")
        self.call("PUT", CONFIGS, dict(key="broken", content="{", format="json"), status=400, code="config_content_invalid")
        # 路由未匹配和框架拒绝的请求也使用同一错误格式。
        self.call("GET", API + "/unknown", status=404, code="endpoint_not_found")
        self.call("PATCH", CONFIGS, dict(key="oversize"), status=405, code="method_not_allowed")
        self.call("GET", CONFIGS, {"key": "oversize"}, headers={"Origin": "https://evil.example.com"},
                  status=403, code="cross_site_request")
        self.assertEqual(self.hosts(service=key["service"]), [])

    # 等待可观察状态变化，不依赖固定的清理任务触发时间。
    def test_heartbeat_recovery_and_expiry(self):
        key = dict(service="worker", ip="127.0.0.1", port=8082)
        self.call("POST", HEARTBEAT, key, status=404, code="instance_not_found")
        created = self.call("POST", INSTANCES, key, status=201)
        self.assertTrue(created["ephemeral"])
        self.assertEqual((created["namespaceId"], created["group"], created["zone"]),
                         ("public", "DEFAULT_GROUP", "DEFAULT"))

        def wait_for_states(states):
            deadline = time.monotonic() + 5
            while True:
                actual = [i["healthy"] for i in self.hosts(service="worker")]
                if actual == states:
                    return
                if time.monotonic() > deadline:
                    self.fail(f"实例健康状态应为 {states}，实际为 {actual}")
                time.sleep(0.06)

        wait_for_states([True])
        wait_for_states([False])
        self.assertEqual(self.hosts(service="worker", availableOnly="true"), [])
        beat = self.call("POST", HEARTBEAT, key)
        self.assertGreater(beat["intervalMs"], 0)
        wait_for_states([True])
        self.assertGreater(self.call("GET", INSTANCES, key)["lastBeat"], created["lastBeat"])
        wait_for_states([])
        self.call("POST", HEARTBEAT, key, status=404)
        self.call("POST", INSTANCES, key, status=201)
        wait_for_states([True])

    # 验证中文和特殊字符可往返，旧版本既不能覆盖也不能删除新版本。
    def test_config_revisions_and_isolation(self):
        key = dict(namespaceId="dev", group="shop", key="orders.yaml")
        first = "message: '你好 + & = %'\n"
        second = "message: updated\n"
        self.call("GET", CONFIGS, key, status=404)
        publish = dict(key, content=first, format="yaml", expectedRevision=0)
        current = self.call("PUT", CONFIGS, publish)
        self.assertEqual(current["content"], first)
        self.assertEqual(current["format"], "yaml")
        self.assertGreater(current["revision"], 0)
        self.assertEqual(self.call("GET", CONFIGS, key), current)
        self.call("GET", CONFIGS, dict(key, namespaceId="prod"), status=404)
        self.call("GET", CONFIGS, dict(key, group="other"), status=404)
        self.call("PUT", CONFIGS, publish, status=409, code="config_changed")
        self.assertEqual(self.call("GET", OVERVIEW, {"namespaceId": "dev"})["configs"],
                         [dict({k: v for k, v in current.items() if k != "content"}, description="", match=None)])
        edit = dict(publish, content=second, expectedRevision=current["revision"])
        latest = self.call("PUT", CONFIGS, edit)
        self.call("PUT", CONFIGS, dict(edit, content="stale"), status=409, code="config_changed")
        self.call("DELETE", CONFIGS, dict(key, expectedRevision=current["revision"]), status=409, code="config_changed")
        self.assertEqual(self.call("GET", CONFIGS, key)["content"], second)
        self.assertEqual(self.history(key), [latest, current])
        self.assertGreater(latest["revision"], current["revision"])
        remove = dict(key, expectedRevision=latest["revision"])
        self.call("DELETE", CONFIGS, remove, status=204)
        self.call("GET", CONFIGS, key, status=404)
        self.call("DELETE", CONFIGS, remove, status=409)
        self.call("DELETE", CONFIGS, key, status=204)

    # 同一正文更改格式也产生新修订，监听按修订号比较，已删除的键使用 0。
    def test_long_poll(self):
        key = dict(namespaceId="dev", group="shop", key="color")
        initial = self.call("PUT", CONFIGS, dict(key, content="blue", format="text"))

        def listen(revision, timeout):
            probe = dict(items=[dict(key, revision=revision)], timeoutMs=timeout)
            return self.call("POST", WATCH, probe)["changes"]

        self.assertEqual(listen(initial["revision"], 350), [])
        self.assertEqual(listen(0, 500), [dict(key, revision=initial["revision"], deleted=False)])
        with ThreadPoolExecutor(max_workers=1) as worker:
            result = worker.submit(listen, initial["revision"], 5000)
            with self.assertRaises(TimeoutError):
                result.result(timeout=0.25)
            latest = self.call("PUT", CONFIGS, dict(key, content="green", format="text"))
            self.assertEqual(result.result(timeout=3),
                             [dict(key, revision=latest["revision"], deleted=False)])
        changed = self.call("PUT", CONFIGS, dict(key, content="green", format="yaml"))
        self.assertGreater(changed["revision"], latest["revision"])
        self.assertEqual(listen(latest["revision"], 500),
                         [dict(key, revision=changed["revision"], deleted=False)])
        self.call("DELETE", CONFIGS, key, status=204)
        self.assertEqual(listen(changed["revision"], 500), [dict(key, revision=0, deleted=True)])
        self.assertEqual(listen(0, 100), [])

    def test_concurrent_writers(self):
        # 两个客户端基于同一版本编辑时，只有一个提交可以成功。
        key = dict(key="race", group="dev")
        revision = self.call("PUT", CONFIGS, dict(key, content="initial"))["revision"]

        def write(content):
            update = dict(key, content=content, expectedRevision=revision)
            return self.call("PUT", CONFIGS, update, status=None)

        with ThreadPoolExecutor(max_workers=2) as pool:
            codes = sorted(pool.map(write, ("red", "green")))
        self.assertEqual(codes, [200, 409])
        self.assertIn(self.call("GET", CONFIGS, key)["content"], ("red", "green"))
        self.assertEqual(len(self.history(key)), 2)

    # 写锁被其他进程占用时，排队的写入不能占满线程而拖慢读取，锁释放后要全部成功。
    def test_waiting_writers_do_not_block_reads(self):
        self.call("PUT", CONFIGS, dict(key="ready", content="on"))
        lock = sqlite3.connect(Path(self.data.name) / "orbit.db", isolation_level=None)
        self.addCleanup(lock.close)
        lock.execute("BEGIN IMMEDIATE")
        with ThreadPoolExecutor(max_workers=60) as pool:
            writes = [pool.submit(self.call, "PUT", CONFIGS, dict(key=f"queued-{i}", content="on")) for i in range(60)]
            try:
                time.sleep(0.5)
                slowest = 0
                for _ in range(10):
                    started = time.monotonic()
                    self.assertEqual(self.call("GET", CONFIGS, dict(key="ready"))["content"], "on")
                    slowest = max(slowest, time.monotonic() - started)
                self.assertFalse(any(write.done() for write in writes))
            finally:
                lock.execute("ROLLBACK")
            self.assertEqual(len({write.result(timeout=15)["revision"] for write in writes}), len(writes))
        self.assertLess(slowest, 1)

    # 超过保留上限后重启，最新删除标记必须仍然有效。
    def test_history_limit_and_tombstone(self):
        key = dict(key="feature", group="dev")
        for i in range(32):
            self.call("PUT", CONFIGS, dict(key, content=str(i)))
        history = self.history(key)
        self.assertEqual(len(history), 30)
        self.assertEqual(history[-1]["content"], "2")
        self.call("DELETE", CONFIGS, key, status=204)
        self.stop()
        self.start()
        self.call("GET", CONFIGS, key, status=404)
        last = self.history(key)[0]
        self.assertEqual(last["content"], "31")
        self.call("PUT", CONFIGS, dict(key, content=last["content"], expectedRevision=0))
        self.assertEqual(self.call("GET", CONFIGS, key)["content"], "31")

    # 验证同名实例冲突、IPv6、禁用和持久性切换。
    def test_edit_instance_and_filters(self):
        key = dict(service="billing", ip="::1", port=8800)
        self.call("POST", INSTANCES, dict(key, ephemeral=False), status=201)
        self.call("POST", INSTANCES, key, status=409, code="instance_exists")
        self.call("PATCH", INSTANCES, dict(key, enabled=False, weight=2.5))
        self.assertEqual(self.hosts(service="billing", availableOnly="true"), [])
        self.call("PATCH", INSTANCES, dict(key, enabled=True))
        detail = self.call("GET", INSTANCES, key)
        self.assertFalse(detail["ephemeral"])
        self.assertEqual(detail["weight"], 2.5)
        self.assertEqual(len(self.hosts(service="billing", group="DEFAULT_GROUP",
                                        availableOnly="true")), 1)
        self.call("PATCH", INSTANCES, dict(key, metadata="{"), status=400)
        self.call("PATCH", INSTANCES, dict(key, weight="NaN"), status=400)
        self.call("PATCH", INSTANCES, dict(key, ephemeral=True))
        self.stop()
        self.start()
        self.assertEqual(self.hosts(service="billing"), [])

    # 区分单机重启后应保留的配置与持久实例，以及应清空的临时实例。
    def test_restart(self):
        key = dict(key="feature", group="DEFAULT_GROUP")
        self.call("PUT", CONFIGS, dict(key, content="on"))
        host = dict(service="catalog", ip="127.0.0.1")
        self.call("POST", INSTANCES, dict(host, port=8081, ephemeral=False), status=201)
        self.call("POST", INSTANCES, dict(host, port=8082), status=201)
        self.assertEqual(len(self.hosts(service="catalog")), 2)
        self.stop()
        self.start()
        self.assertEqual(self.call("GET", CONFIGS, key)["content"], "on")
        hosts = self.hosts(service="catalog")
        self.assertEqual([h["port"] for h in hosts], [8081])
        self.assertFalse(hosts[0]["ephemeral"])


if __name__ == "__main__":
    unittest.main(verbosity=2)
