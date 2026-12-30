"""构建 Release 后运行 python3 tests/proxy.py。用例代替反向代理提交转发头，检查来源校验、Cookie 和登录限流。"""

from http.client import HTTPConnection
import json
import os
import subprocess
import tempfile
import unittest
from urllib.parse import urlsplit

from cluster import ADMIN, DLL, Node, PROJECT
from orbit_http import CONFIGS, SESSION


SITE = "https://orbit.example.com"
HOST = urlsplit(SITE).netloc


def send(node, method, path, values, headers):
    """完整控制 Host 与转发头，返回状态、Set-Cookie 和响应正文。"""
    connection = HTTPConnection(urlsplit(node.base).netloc, timeout=10)
    try:
        connection.request(method, path, json.dumps(values),
                           {"Host": HOST, "Content-Type": "application/json", **headers})
        response = connection.getresponse()
        body = json.loads(response.read() or b"{}")
        return response.status, response.getheader("Set-Cookie") or "", body
    finally:
        connection.close()


def login(node, client, password=ADMIN, **headers):
    fields = {"Origin": SITE, "X-Forwarded-For": client, "X-Forwarded-Proto": "https"}
    fields.update((name.replace("_", "-"), value) for name, value in headers.items())
    return send(node, "POST", SESSION, dict(username="admin", password=password), fields)


class ReverseProxy(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        if os.environ.get("ORBIT_TEST_BUILT") != "1":
            subprocess.run([os.environ.get("DOTNET", "dotnet"), "build", "-m:1", "-c", "Release"], cwd=PROJECT, check=True)

    def start(self, **settings):
        data = tempfile.TemporaryDirectory()
        self.addCleanup(data.cleanup)
        node = Node(data.name, "alpha", "proxy")
        self.addCleanup(node.stop)
        node.start(Orbit__AllowRemote="true", **settings)
        return node

    def test_trusted_proxy_restores_the_browser_origin(self):
        node = self.start(Orbit__TrustedProxies="127.0.0.1, 192.0.2.10/32, 2001:db8::/32")
        status, cookie, _ = login(node, "198.51.100.1")
        self.assertEqual(status, 200)
        self.assertIn("; secure", cookie.lower())
        forwarded = {"Origin": SITE, "X-Forwarded-For": "198.51.100.1", "X-Forwarded-Proto": "https",
                     "Cookie": cookie.split(";", 1)[0], "X-Orbit": "console"}
        self.assertEqual(send(node, "PUT", CONFIGS, dict(key="proxied", content="ok"), forwarded)[0], 200)
        # 部分代理会在 Host 中附带默认端口。
        self.assertEqual(login(node, "198.51.100.2", Host=HOST + ":443")[0], 200)

        for origin in ("https://evil.example.com", "http://orbit.example.com", SITE + ":8443", "null"):
            with self.subTest(origin=origin):
                status, _, problem = login(node, "198.51.100.3", Origin=origin)
                self.assertEqual((status, problem["code"]), (403, "cross_site_request"))
        status, _, problem = login(node, "198.51.100.3", X_Forwarded_Proto="http")
        self.assertEqual((status, problem["code"]), (403, "proxy_not_trusted"))
        self.assertIn("Orbit__TrustedProxies", problem["detail"])

    def test_login_limit_follows_the_real_client(self):
        node = self.start(Orbit__TrustedProxies="127.0.0.1,192.0.2.10")
        attempts = [login(node, "198.51.100.7", "wrong")[0] for _ in range(13)]
        self.assertEqual(attempts, [401] * 12 + [429])
        # 客户端自行填写的地址位于左侧，不能换取新的额度。经过两级代理时仍识别同一来源。
        status, _, problem = login(node, "203.0.113.5, 198.51.100.7")
        self.assertEqual((status, problem["code"]), (429, "rate_limited"))
        self.assertEqual(login(node, "198.51.100.7, 192.0.2.10")[0], 429)
        self.assertEqual(login(node, "198.51.100.8, 192.0.2.10")[0], 200)

    def test_unregistered_sources_cannot_forward(self):
        for settings in ({}, dict(Orbit__TrustedProxies="192.0.2.0/24")):
            with self.subTest(**settings):
                node = self.start(**settings)
                status, cookie, problem = login(node, "198.51.100.1")
                self.assertEqual((status, cookie, problem["code"]), (403, "", "proxy_not_trusted"))
                self.assertIn("Orbit__TrustedProxies", problem["detail"])
                # 直接访问仍可登录，每次更换伪造的来源地址也共用同一份额度。
                plain = dict(Origin="http://" + HOST)
                self.assertNotIn("secure", login(node, "198.51.100.1", **plain)[1].lower())
                attempts = [login(node, f"198.51.100.{i}", "wrong", **plain)[0] for i in range(12)]
                self.assertEqual(attempts, [401] * 11 + [429])

    def test_rejects_unsafe_settings(self):
        remote = dict(Orbit__AllowRemote="true", Orbit__AdminToken=ADMIN)
        cases = [dict(remote, Orbit__TrustedProxies=value)
                 for value in ("0.0.0.0/0", "::/0", "10.1", "10.0.0.5/8", "10.0.0.0/33", "proxy.local")]
        cases.append(dict(Orbit__AdminToken=ADMIN, Orbit__TrustedProxies="127.0.0.1"))
        base = {k: v for k, v in os.environ.items() if not k.lower().startswith("orbit__")}
        with tempfile.TemporaryDirectory() as data:
            for case in cases:
                with self.subTest(value=case["Orbit__TrustedProxies"]):
                    run = subprocess.run(
                        [os.environ.get("DOTNET", "dotnet"), str(DLL)], cwd=PROJECT, capture_output=True, timeout=20,
                        env=dict(base, ASPNETCORE_URLS="http://127.0.0.1:0", Orbit__DataDirectory=data, **case))
                    self.assertNotEqual(run.returncode, 0)
                    self.assertIn(b"Orbit__TrustedProxies", run.stderr)
            self.assertEqual(os.listdir(data), [])


if __name__ == "__main__":
    unittest.main(verbosity=2)
