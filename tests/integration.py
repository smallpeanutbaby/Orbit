"""Orbit 本地黑盒测试。运行 python3 tests/integration.py，依赖 .NET 10 SDK。"""

import hashlib
import json
import os
from pathlib import Path
import socket
import subprocess
import tempfile
import time
import unittest
from concurrent.futures import ThreadPoolExecutor, TimeoutError
from urllib.error import HTTPError, URLError
from urllib.parse import urlencode, unquote_plus
from urllib.request import build_opener, ProxyHandler, Request


PROJECT = Path(__file__).resolve().parents[1] / "src" / "Orbit"
DOTNET = os.environ.get("DOTNET", "dotnet")
INSTANCE = "/nacos/v1/ns/instance"
CONFIG = "/nacos/v1/cs/configs"
LOCAL = build_opener(ProxyHandler({}))


class ApiTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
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
                        return
            except (URLError, OSError):
                pass
            time.sleep(0.05)
        self.stop()
        self.log.seek(0)
        self.fail("服务未就绪\n" + self.log.read().decode("utf-8", errors="replace"))

    def stop(self):
        if self.proc is not None and self.proc.poll() is None:
            self.proc.terminate()
            try:
                self.proc.wait(timeout=5)
            except subprocess.TimeoutExpired:
                self.proc.kill()
                self.proc.wait()

    def request(self, method, path, values=None, *, status=200, headers=None, query=False):
        params = urlencode(values or {})
        data = None
        if method in ("GET", "DELETE") or query:
            if params:
                path += "?" + params
        else:
            data = params.encode()
        req = Request(self.base + path, data=data, headers=headers or {}, method=method)
        try:
            response = LOCAL.open(req, timeout=8)
        except HTTPError as err:
            response = err
        with response:
            text = response.read().decode()
            self.assertEqual(response.status, status, f"{method} {path} -> {text[:300]}")
            return text

    def get_json(self, path, values):
        return json.loads(self.request("GET", path, values))

    def hosts(self, **values):
        return self.get_json(INSTANCE + "/list", values)["hosts"]

    def test_registry(self):
        service = dict(namespaceId="dev", groupName="shop", serviceName="orders")
        key = dict(service, ip="127.0.0.1", port=8081, clusterName="east")
        self.request("POST", INSTANCE, dict(key, port=0), status=400)
        self.request("PUT", INSTANCE, dict(key, weight=2), status=404)
        self.assertEqual(self.request("POST", INSTANCE, dict(key, ephemeral="false"),
                                      query=True), "ok")
        self.request("PUT", INSTANCE, dict(key, ephemeral="false", weight=2.5,
                                          metadata='{"zone":"A"}'))
        detail = self.get_json(INSTANCE, key)
        self.assertEqual(detail["weight"], 2.5)
        self.assertEqual(detail["metadata"], {"zone": "A"})
        self.assertEqual(len(self.hosts(**service, clusters="east")), 1)
        self.assertEqual(self.hosts(**service, clusters="west"), [])
        self.assertEqual(self.hosts(**dict(service, namespaceId="prod")), [])
        self.assertEqual(self.hosts(**dict(service, groupName="other")), [])
        listing = self.get_json("/nacos/v1/ns/service/list", dict(
            namespaceId="dev", groupName="shop", pageNo=1, pageSize=10))
        self.assertEqual(listing["count"], 1)
        self.assertEqual(listing["doms"], ["orders"])
        self.assertEqual(self.request("DELETE", INSTANCE, key), "ok")
        self.request("GET", INSTANCE, key, status=404)
        self.assertEqual(self.hosts(**service), [])

    def test_heartbeat_recovery_and_expiry(self):
        key = dict(serviceName="worker", ip="127.0.0.1", port=8082)
        self.request("POST", INSTANCE, key)

        def wait_for_states(states):
            deadline = time.monotonic() + 5
            while True:
                actual = [i["healthy"] for i in self.hosts(serviceName="worker")]
                if actual == states:
                    return
                if time.monotonic() > deadline:
                    self.fail(f"实例健康状态应为 {states}，实际为 {actual}")
                time.sleep(0.06)

        wait_for_states([True])
        wait_for_states([False])
        self.assertEqual(self.hosts(serviceName="worker", healthyOnly="true"), [])
        beat = dict(serviceName="worker", beat=json.dumps(dict(key, cluster="DEFAULT")))
        response = json.loads(self.request("PUT", INSTANCE + "/beat", beat))
        self.assertEqual(response["code"], 10200)
        self.assertGreater(response["clientBeatInterval"], 0)
        wait_for_states([True])
        wait_for_states([])

    def test_config_revisions_and_isolation(self):
        key = dict(tenant="dev", group="shop", dataId="orders.yaml")
        first = "message: '你好 + & = %'\n"
        second = "message: updated\n"
        self.request("GET", CONFIG, key, status=404)
        publish = dict(key, content=first, type="yaml", expectedRevision=0)
        self.assertEqual(self.request("POST", CONFIG, publish), "true")
        self.assertEqual(self.request("GET", CONFIG, key), first)
        self.request("GET", CONFIG, dict(key, tenant="prod"), status=404)
        self.request("GET", CONFIG, dict(key, group="other"), status=404)
        self.request("POST", CONFIG, publish, status=409)
        current = self.get_json("/api/overview", {"namespaceId": "dev"})["configs"][0]
        self.assertEqual(current["type"], "yaml")
        edit = dict(publish, content=second, expectedRevision=current["revision"])
        self.request("POST", CONFIG, edit)
        self.request("POST", CONFIG, dict(edit, content="stale"), status=409)
        self.request("DELETE", CONFIG, dict(key, expectedRevision=current["revision"]), status=409)
        self.assertEqual(self.request("GET", CONFIG, key), second)
        history = self.get_json("/api/history", dict(namespaceId="dev", group="shop",
                                                     dataId="orders.yaml"))
        self.assertEqual([v["content"] for v in history], [second, first])
        self.assertGreater(history[0]["revision"], current["revision"])
        remove = dict(key, expectedRevision=history[0]["revision"])
        self.assertEqual(self.request("DELETE", CONFIG, remove), "true")
        self.request("GET", CONFIG, key, status=404)

    def test_long_poll(self):
        key = dict(tenant="dev", group="shop", dataId="color")
        self.request("POST", CONFIG, dict(key, content="blue"))

        def listen(content, timeout):
            # MD5 仅用作 Nacos v1 协议中的内容标记。
            digest = hashlib.md5(content.encode()).hexdigest()
            watch = {"Listening-Configs": f"color\x02shop\x02{digest}\x02dev\x01"}
            headers = {"Long-Pulling-Timeout": str(timeout)}
            return unquote_plus(self.request("POST", CONFIG + "/listener", watch,
                                             headers=headers))

        self.assertEqual(listen("blue", 350), "")
        changed = "color\x02shop\x02dev\x01"
        with ThreadPoolExecutor(max_workers=1) as worker:
            result = worker.submit(listen, "blue", 5000)
            with self.assertRaises(TimeoutError):
                result.result(timeout=0.25)
            self.request("POST", CONFIG, dict(key, content="green"))
            self.assertEqual(result.result(timeout=3), changed)
        self.request("DELETE", CONFIG, key)
        self.assertEqual(listen("green", 500), changed)

    def test_concurrent_writers(self):
        # 两个客户端基于同一版本编辑时，只有一个提交可以成功。
        key = dict(dataId="race", group="dev")
        self.request("POST", CONFIG, dict(key, content="initial"))
        revision = self.get_json("/api/overview", {})["configs"][0]["revision"]

        def write(content):
            body = urlencode(dict(key, content=content, expectedRevision=revision)).encode()
            try:
                with LOCAL.open(self.base + CONFIG, data=body, timeout=5) as response:
                    return response.status
            except HTTPError as e:
                e.close()
                return e.code

        with ThreadPoolExecutor(max_workers=2) as pool:
            codes = sorted(pool.map(write, ("red", "green")))
        self.assertEqual(codes, [200, 409])
        self.assertIn(self.request("GET", CONFIG, key), ("red", "green"))
        self.assertEqual(len(self.get_json("/api/history", key)), 2)

    def test_history_limit_and_tombstone(self):
        key = dict(dataId="feature", group="dev")
        for i in range(32):
            self.request("POST", CONFIG, dict(key, content=str(i)))
        history = self.get_json("/api/history", key)
        self.assertEqual(len(history), 30)
        self.assertEqual(history[-1]["content"], "2")
        self.request("DELETE", CONFIG, key)
        self.stop()
        self.start()
        self.request("GET", CONFIG, key, status=404)
        last = self.get_json("/api/history", key)[0]
        self.assertEqual(last["content"], "31")
        self.request("POST", CONFIG, dict(key, content=last["content"], expectedRevision=0))
        self.assertEqual(self.request("GET", CONFIG, key), "31")

    def test_edit_instance_and_filters(self):
        key = dict(serviceName="billing", ip="::1", port=8800)
        self.request("POST", INSTANCE, dict(key, ephemeral="false", createOnly="true"))
        self.request("POST", INSTANCE, dict(key, createOnly="true"), status=409)
        self.request("PUT", INSTANCE, dict(key, enabled="false", weight=2.5))
        self.assertEqual(self.hosts(serviceName="billing", healthyOnly="true"), [])
        self.request("PUT", INSTANCE, dict(key, enabled="true"))
        detail = self.get_json(INSTANCE, key)
        self.assertFalse(detail["ephemeral"])
        self.assertEqual(detail["weight"], 2.5)
        self.assertEqual(len(self.hosts(serviceName="DEFAULT_GROUP@@billing",
                                        healthyOnly="true")), 1)
        self.request("PUT", INSTANCE, dict(key, metadata="{"), status=400)
        self.request("PUT", INSTANCE, dict(key, weight="NaN"), status=400)
        self.request("PUT", INSTANCE, dict(key, ephemeral="true"))
        self.stop()
        self.start()
        self.assertEqual(self.hosts(serviceName="billing"), [])

    def test_restart(self):
        key = dict(dataId="feature", group="DEFAULT_GROUP")
        self.request("POST", CONFIG, dict(key, content="on"))
        host = dict(serviceName="catalog", ip="127.0.0.1")
        self.request("POST", INSTANCE, dict(host, port=8081, ephemeral="false"))
        self.request("POST", INSTANCE, dict(host, port=8082))
        self.assertEqual(len(self.hosts(serviceName="catalog")), 2)
        self.stop()
        self.start()
        self.assertEqual(self.request("GET", CONFIG, key), "on")
        hosts = self.hosts(serviceName="catalog")
        self.assertEqual([h["port"] for h in hosts], [8081])
        self.assertFalse(hosts[0]["ephemeral"])


if __name__ == "__main__":
    unittest.main(verbosity=2)
