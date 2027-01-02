"""构建 Release 后运行 python3 tests/security.py。用例扮演攻击者，检查越权、异常输入、登录记录和本机文件权限。"""

from base64 import b64encode
from concurrent.futures import ThreadPoolExecutor
from http.client import HTTPConnection
import os
from pathlib import Path
import re
import socket
import subprocess
import tempfile
import unittest
from urllib.parse import urlsplit

from cluster import ADMIN, Node, PROJECT, READER, RUN, WRITER
from orbit_http import API, CONFIGS, DISCOVERY, INSTANCES, OVERVIEW, SERVICES, SESSION


ROOT = Path(__file__).resolve().parents[1]
# 从接口文档取得全部操作，新增接口时不需要修改用例。
OPERATIONS = re.findall(r"^  (/\S+):\n((?:    .*\n|\n)+)", (ROOT / "docs" / "openapi.yaml").read_text(encoding="utf-8"), re.M)
PUBLIC = {("GET", "/health"), ("GET", "/health/live"), ("GET", "/health/read"), ("POST", SESSION), ("DELETE", SESSION)}


def raw(node, method, path, body=None, **headers):
    """不经过校验直接发送，返回状态和正文。"""
    connection = HTTPConnection(urlsplit(node.base).netloc, timeout=10)
    try:
        connection.request(method, path, body, {name.replace("_", "-"): value for name, value in headers.items()})
        response = connection.getresponse()
        return response.status, response.read()
    finally:
        connection.close()


def basic(username, password):
    return dict(Authorization="Basic " + b64encode(f"{username}:{password}".encode()).decode())


def grant(resource, name, access="write"):
    return dict(namespaceId="public", group="team", resource=resource, name=name, access=access)


class SecurityTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        if os.environ.get("ORBIT_TEST_BUILT") != "1":
            subprocess.run([os.environ.get("DOTNET", "dotnet"), "build", "-m:1", "-c", "Release"], cwd=PROJECT, check=True)
        cls.temp = tempfile.TemporaryDirectory()
        cls.log_path = Path(cls.temp.name) / "log.txt"
        cls.log = cls.log_path.open("wb")
        cls.data = Path(cls.temp.name) / "data"
        cls.node = Node(str(cls.data), "security-" + RUN, "security")
        cls.node.log = cls.log
        cls.addClassCleanup(cls.temp.cleanup)
        cls.addClassCleanup(cls.log.close)
        cls.addClassCleanup(cls.node.stop)
        cls.node.start(Orbit__AllowRemote="true", Orbit__KeyDirectory=str(Path(cls.temp.name) / "keys"))

    def logs(self):
        return self.log_path.read_text(encoding="utf-8", errors="replace")

    def test_every_documented_operation_requires_a_valid_token(self):
        checked = 0
        for path, body in OPERATIONS:
            for method in re.findall(r"^    (get|put|post|delete|patch):", body, re.M):
                method = method.upper()
                if (method, path) in PUBLIC:
                    continue
                target = re.sub(r"\{\w+\}", "1", path)
                for name, headers in (("匿名", {}), ("伪造", dict(Authorization="Bearer orb_" + "0" * 64)),
                                      ("空令牌", dict(Authorization="Bearer ")), ("没有编码", dict(Authorization="Basic " + ADMIN)),
                                      ("密码错误", basic("admin", "x" * 48)), ("账号与密码不匹配", basic("admin", READER)),
                                      ("其他方案", dict(Authorization="Digest " + ADMIN))):
                    with self.subTest(method=method, path=path, token=name):
                        self.assertEqual(raw(self.node, method, target, **headers)[0], 401)
                checked += 1
        self.assertGreater(checked, 45)

    def test_malformed_passwords_are_rejected(self):
        encode = lambda value: b64encode(value).decode()
        for value in ("", " ", "=", "%%%", encode(b""), encode(b":"), encode(b"admin"), encode(b":" + ADMIN.encode()),
                      encode(b"admin:"), encode(b"\xff\xfe:\xff"), encode(b"admin\0:" + ADMIN.encode()), encode(b"admin:" + ADMIN.encode() + b"\n"),
                      encode(b"ADMIN:" + ADMIN.encode()), encode(b"admin:" + b"x" * 6000), encode(b"admin:" + ADMIN.encode())[:-3]):
            with self.subTest(value=value[:40]):
                self.assertEqual(raw(self.node, "GET", API + "/overview", Authorization="Basic " + value)[0], 401)
        self.assertEqual(raw(self.node, "GET", API + "/overview", **basic("admin", ADMIN))[0], 200)
        # 收到认证要求后，浏览器会保存密码并自动附加到以后的请求，其他网站就能借此冒用登录状态。
        connection = HTTPConnection(urlsplit(self.node.base).netloc, timeout=10)
        self.addCleanup(connection.close)
        connection.request("GET", API + "/overview")
        self.assertIsNone(connection.getresponse().getheader("WWW-Authenticate"))

    def test_scoped_accounts_cannot_reach_other_resources(self):
        call = self.node.call
        for name in ("mine", "Mine", "other"):
            call("PUT", CONFIGS, dict(key=name, group="team", content="secret-" + name))
            call("PUT", SERVICES + "/settings", dict(service=name, group="team", protectThreshold=0, description="secret-" + name))
        token = call("POST", API + "/accounts", dict(username="scoped", kind="service",
                     grants=[grant("config", "mine"), grant("service", "mine")]), status=201)["token"]
        # 名称只差大小写也是不同的资源，不能因数据库的比较规则而放行。
        for name in ("Mine", "other"):
            key, service = dict(key=name, group="team"), dict(service=name, group="team")
            address = dict(service, ip="10.0.0.1", port=80)
            attempts = [("GET", CONFIGS, key), ("GET", CONFIGS + "/history", key), ("DELETE", CONFIGS, key),
                        ("PUT", CONFIGS, dict(key, content="x")),
                        ("POST", CONFIGS + "/watch", dict(items=[dict(key="mine", group="team"), key], timeoutMs=0)),
                        ("POST", CONFIGS + "/restore", dict(key, revision=1, expectedRevision=1)),
                        ("POST", CONFIGS + "/import", dict(items=[dict(key, content="x")])),
                        ("POST", CONFIGS + "/releases", dict(key, content="x", expectedRevision=1)),
                        ("POST", CONFIGS + "/clone", dict(key, sourceRevision=1, targetNamespaceId="public", targetKey="mine")),
                        ("POST", CONFIGS + "/clone", dict(key="mine", group="team", sourceRevision=1, targetNamespaceId="public", targetKey=name)),
                        ("GET", SERVICES + "/instances", service), ("PUT", SERVICES + "/settings", dict(service, protectThreshold=0)),
                        ("POST", API + "/instances", address), ("POST", API + "/instances/heartbeat", address),
                        ("POST", API + "/instances/batch", dict(action="register", items=[dict(address, service="mine"), address]))]
            for method, path, values in attempts:
                with self.subTest(method=method, path=path, name=name):
                    call(method, path, values, token=token, status=403, code="permission_denied")
        for path in ("/overview", "/configs/list", "/configs/export", "/configs/releases", "/applications", "/services?group=team"):
            with self.subTest(path=path):
                status, body = raw(self.node, "GET", API + path, Authorization="Bearer " + token)
                self.assertEqual(status, 200)
                self.assertNotRegex(body, rb"secret-(Mine|other)|\"(Mine|other)\"")

    def test_merged_requests_keep_every_account_apart(self):
        """同时到达的请求会合并成一个事务。各账号仍只能访问自己的资源，审计也记在各自名下。"""
        accounts = {}
        for index in range(6):
            name = f"tenant{index}"
            grants = [grant("config", name), grant("service", name)]
            accounts[name] = self.node.call("POST", API + "/accounts", dict(username=name, kind="service", grants=grants),
                                            status=201)["token"]
            self.node.call("PUT", CONFIGS, dict(group="team", key=name, content="secret of " + name))
            self.node.call("POST", INSTANCES, dict(group="team", service=name, ip="127.0.0.1", port=9000 + index,
                                                   ephemeral=False), status=201)
        names = list(accounts)

        def use(turn):
            index = turn % len(names)
            name, other, token = names[index], names[(index + 1 + turn // 6 % 5) % 6], accounts[names[index]]
            mine, theirs = dict(group="team", key=name), dict(group="team", key=other)
            self.assertTrue(self.node.get(CONFIGS, mine, token=token)["content"].startswith("secret of " + name))
            hosts = self.node.get(DISCOVERY, dict(group="team", service=name), token=token)["items"]
            self.assertEqual([(host["service"], host["port"]) for host in hosts], [(name, 9000 + index)])
            self.node.get(CONFIGS, theirs, token=token, status=403)
            self.node.get(DISCOVERY, dict(group="team", service=other), token=token, status=403)
            self.node.call("PUT", CONFIGS, dict(theirs, content="stolen"), token=token, status=403)
            saved = self.node.call("PUT", CONFIGS, dict(mine, content=f"secret of {name} {turn}"), token=token)
            self.assertEqual(saved["content"], f"secret of {name} {turn}")

        with ThreadPoolExecutor(24) as pool:
            list(pool.map(use, range(240)))
        events = [event for event in self.node.get(OVERVIEW)["events"] if event["action"] == "config.publish"]
        self.assertTrue(events)
        for event in events:
            if event["target"].startswith("team/tenant"):
                self.assertIn(event["actor"], (event["target"].removeprefix("team/"), "admin"))

    def test_unsupported_encodings_are_client_errors(self):
        for charset in ("utf-7", "nope", "utf-16", '"'):
            for path in (SESSION, CONFIGS + "/watch"):
                with self.subTest(charset=charset, path=path):
                    status, body = raw(self.node, "POST", path, b"{}", Authorization="Bearer " + ADMIN,
                                       Content_Type="application/json; charset=" + charset)
                    self.assertEqual(status, 415, body)
        for charset in ("utf-8", "UTF-8", '"utf-8"'):
            status, _ = raw(self.node, "POST", CONFIGS + "/watch", b'{"items":[{"key":"absent"}],"timeoutMs":0}',
                            Authorization="Bearer " + ADMIN, Content_Type="application/json;charset=" + charset)
            self.assertEqual(status, 200, charset)
        self.assertNotIn("InvalidOperationException", self.logs())

    def test_repeated_fields_are_rejected(self):
        # 不同程序对重复字段的取值不同，前面的网关检查的可能不是服务端执行的内容。
        for path, body in ((CONFIGS, b'{"key":"twice","content":"one","content":"two"}'),
                           (CONFIGS, b'{"key":"twice","Key":"other","content":"one"}'),
                           (API + "/accounts", b'{"username":"twice","kind":"service","kind":"person","grants":[]}')):
            method = "PUT" if path == CONFIGS else "POST"
            with self.subTest(path=path, body=body):
                status, answer = raw(self.node, method, path, body, Authorization="Bearer " + ADMIN, Content_Type="application/json")
                self.assertEqual(status, 400, answer)
        self.node.get(CONFIGS, dict(key="twice"), status=404)

    def test_releases_cannot_be_reached_from_another_namespace(self):
        call, releases = self.node.call, CONFIGS + "/releases"
        for namespace in ("north", "south"):
            call("PUT", API + "/namespaces", dict(namespaceId=namespace, description=""), status=204)
        current = call("PUT", CONFIGS, dict(namespaceId="south", key="plan", content="secret-stable"))
        release = call("POST", releases, dict(namespaceId="south", key="plan", content="secret-canary",
                                              expectedRevision=current["revision"], percentage=10))
        token = call("POST", API + "/accounts", dict(username="northern", kind="person", grants=[
            dict(namespaceId="north", group="*", resource="config", name="*", access="approve")]), status=201)["token"]
        for namespace in ("north", "south"):
            for method, action in (("GET", ""), ("POST", "/approve"), ("POST", "/reject"), ("POST", "/cancel"), ("POST", "/promote")):
                with self.subTest(namespace=namespace, action=action):
                    status, body = raw(self.node, method, f"{releases}/{release['id']}{action}?namespaceId={namespace}",
                                       Authorization="Bearer " + token)
                    self.assertIn(status, (403, 404))
                    self.assertNotIn(b"secret", body)
        self.assertEqual(self.node.get(f"{releases}/{release['id']}", dict(namespaceId="south")), release)

    def test_static_files_stay_inside_the_web_root(self):
        address = urlsplit(self.node.base)
        for path in ("/../appsettings.json", "/..%2f..%2fappsettings.json", "/%2e%2e/%2e%2e/etc/passwd", "/..%5c..%5cappsettings.json",
                     "/appsettings.json", "/Orbit.dll", "/orbit.db", "/admin-password", "//etc/passwd"):
            with self.subTest(path=path), socket.create_connection((address.hostname, address.port), 5) as link:
                link.sendall(f"GET {path} HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n".encode())
                self.assertRegex(link.makefile("rb").readline(), rb"^HTTP/1\.1 4\d\d ")

    def test_hostile_documents_are_rejected(self):
        entity = '<!DOCTYPE a [<!ENTITY x SYSTEM "file:///etc/passwd">]><a>&x;</a>'
        cases = dict(xml=["<a>" * 36000 + "</a>" * 36000, "<a>" * 65 + "</a>" * 65, entity],
                     yaml=["[" * 120000, "- " * 65 + "x"], json=["[" * 65 + "]" * 65])
        for kind, documents in cases.items():
            for index, content in enumerate(documents):
                with self.subTest(format=kind, index=index):
                    self.node.call("PUT", CONFIGS, dict(key="hostile", format=kind, content=content),
                                   status=400, code="config_content_invalid")
        for kind, content in dict(xml="<a>" * 64 + "</a>" * 64, yaml="- " * 64 + "x", json="[" * 64 + "]" * 64).items():
            self.node.call("PUT", CONFIGS, dict(key="deep-" + kind, format=kind, content=content))

    def test_failed_sign_ins_are_recorded_without_credentials(self):
        def total():
            _, body = raw(self.node, "GET", "/metrics", Authorization="Bearer " + ADMIN)
            return int(re.search(rb"^orbit_login_failures_total (\d+)$", body, re.M)[1])

        before, mistyped = total(), "orb_" + "7" * 64
        self.node.call("POST", SESSION, dict(username=mistyped, password="wrong"), token=None, status=401, code="invalid_credentials")
        self.assertEqual(total(), before + 1)
        self.assertIn("登录失败，来源 127.0.0.1", self.logs())
        for secret in (mistyped, ADMIN, WRITER, READER):
            self.assertNotIn(secret, self.logs())

    @unittest.skipIf(os.name == "nt", "Windows 使用目录继承的访问控制")
    def test_local_users_cannot_open_the_data_directory(self):
        self.assertEqual((Path(self.temp.name) / "keys").stat().st_mode & 0o777, 0o700)
        if os.environ.get("ORBIT_TEST_PROVIDER"):
            return
        self.assertEqual(self.data.stat().st_mode & 0o777, 0o700)
        self.assertNotIn("chmod 700", self.logs())
        with tempfile.TemporaryDirectory() as root:
            shared, output = Path(root) / "shared", Path(root) / "log.txt"
            shared.mkdir()
            shared.chmod(0o755)
            node = Node(str(shared), "exposed-" + RUN, "exposed")
            with output.open("wb") as node.log:
                try:
                    node.start()
                finally:
                    node.stop()
            # 已有目录的权限可能是有意设置的，只提示，不修改。
            self.assertEqual(shared.stat().st_mode & 0o777, 0o755)
            self.assertIn(f"chmod 700 {shared}", output.read_text(encoding="utf-8"))


if __name__ == "__main__":
    unittest.main(verbosity=2)
