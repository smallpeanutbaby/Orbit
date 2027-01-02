"""验证默认启用认证、自动生成的管理员密码和应用的账号密码接入。运行前构建 Release。"""

from http.cookiejar import CookieJar
import os
from pathlib import Path
import secrets
import socket
import subprocess
import tempfile
import time
import unittest
from urllib.error import URLError

from cluster import DLL, PROJECT, RUN, Node
from orbit_http import API, CONFIGS, INSTANCES, OVERVIEW, SESSION, admin_account, request


ACCOUNTS = API + "/accounts"


class Server:
    """只带用例指定的设置启动服务端，保留日志供断言。"""

    def __init__(self, data, **settings):
        with socket.socket() as sock:
            sock.bind(("127.0.0.1", 0))
            self.base = f"http://127.0.0.1:{sock.getsockname()[1]}"
        env = {k: v for k, v in os.environ.items() if not k.lower().startswith("orbit__")}
        env.update(ASPNETCORE_URLS=self.base, Orbit__DataDirectory=str(data), **settings)
        self.log = tempfile.TemporaryFile()
        self.proc = subprocess.Popen([os.environ.get("DOTNET", "dotnet"), str(DLL)], cwd=PROJECT, env=env,
                                     stdout=self.log, stderr=subprocess.STDOUT)

    def output(self):
        self.log.seek(0)
        return self.log.read().decode("utf-8", errors="replace")

    def ready(self):
        deadline = time.monotonic() + 30
        while self.proc.poll() is None and time.monotonic() < deadline:
            try:
                # 503 表示节点尚未就绪，应继续等待。
                if self.call("GET", "/health", status=None) == 200:
                    return self
            except (URLError, OSError):
                pass
            time.sleep(0.05)
        raise AssertionError("服务未就绪\n" + self.output())

    def call(self, method, path, values=None, **options):
        return request(self.base, method, path, values, **options)

    def stop(self):
        if self.proc.poll() is None:
            self.proc.terminate()
            self.proc.wait(timeout=10)
        self.log.close()


class DefaultPasswordTests(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.data = Path(folder.name) / "data"
        self.file = self.data / "admin-password"

    def start(self, **settings):
        server = Server(self.data, **settings)
        self.addCleanup(server.stop)
        return server

    def fails(self, message, **settings):
        server = self.start(**settings)
        self.assertNotEqual(server.proc.wait(timeout=20), 0)
        self.assertIn(message, server.output())

    def test_first_start_requires_the_generated_password(self):
        """未做任何设置时，后台和接口都要求账号密码。密码只在首次启动时写入日志，重启后不变。"""
        server = self.start().ready()
        account = admin_account(self.data)
        password = account[1]
        self.assertGreaterEqual(len(password), 24)
        self.assertEqual(server.output().count(password), 1)
        self.assertIn("用户名 admin", server.output())
        if os.name != "nt":
            self.assertEqual(self.file.stat().st_mode & 0o777, 0o600)
            self.assertEqual(self.data.stat().st_mode & 0o777, 0o700)
        self.assertEqual([item.name for item in self.data.glob("admin-password*")], ["admin-password"])

        problem = server.call("GET", OVERVIEW, status=401, code="authentication_required")
        self.assertIn("应用接入须提供账号和密码", problem["detail"])
        host = dict(service="orders", ip="127.0.0.1", port=8081)
        server.call("POST", INSTANCES, host, status=401)
        server.call("PUT", CONFIGS, dict(key="color", content="blue"), status=401)
        browser = CookieJar()
        server.call("POST", SESSION, dict(username="admin", password="x" * 32), cookies=browser, status=401, code="invalid_credentials")
        server.call("POST", SESSION, dict(username="admin", password=password), cookies=browser)
        self.assertEqual(server.call("GET", OVERVIEW, cookies=browser)["username"], "admin")
        server.call("POST", INSTANCES, host, account=account, status=201)
        server.stop()

        restarted = self.start().ready()
        self.assertEqual(admin_account(self.data), account)
        restarted.call("GET", OVERVIEW, account=account)
        self.assertNotIn(password, restarted.output())
        self.assertIn(str(self.file), restarted.output())

    def test_password_sources(self):
        """可以改写密码文件，内容无效时拒绝启动。设置了 AdminToken 时不生成也不读取文件。"""
        self.data.mkdir()
        self.file.write_text("short\n", encoding="ascii")
        self.fails("管理员密码文件")
        chosen = "chosen-by-the-operator-2026"
        self.file.write_text(chosen + "\n", encoding="ascii")
        # 允许远程访问时同样使用保存的密码，不要求另外设置。
        server = self.start(Orbit__AllowRemote="true").ready()
        server.call("GET", OVERVIEW, status=401)
        server.call("GET", OVERVIEW, account=("admin", chosen))
        server.stop()
        explicit = secrets.token_hex(24)
        server = self.start(Orbit__AdminToken=explicit).ready()
        server.call("GET", OVERVIEW, account=("admin", explicit))
        server.call("GET", OVERVIEW, account=("admin", chosen), status=401)
        server.stop()
        self.file.unlink()
        self.start(Orbit__AdminToken=explicit).ready()
        self.assertFalse(self.file.exists())

    def test_nodes_started_together_share_one_password(self):
        """共用 SQLite 数据目录的多个节点同时首次启动，得到同一个密码。"""
        nodes = [self.start(Orbit__Mode="Cluster", Orbit__NodeId=f"node-{i}") for i in range(3)]
        for node in nodes:
            node.ready()
        account = admin_account(self.data)
        for node in nodes:
            node.call("GET", OVERVIEW, account=account)
        self.assertEqual(sum(node.output().count(account[1]) for node in nodes), 1)

    def test_authentication_can_be_turned_off_for_local_access(self):
        """只有明确关闭认证时，本机请求才免登录。账号管理仍然不可用。"""
        server = self.start(Orbit__AllowAnonymous="true").ready()
        overview = server.call("GET", OVERVIEW)
        self.assertEqual((overview["authEnabled"], overview["role"]), (False, "admin"))
        server.call("PUT", CONFIGS, dict(key="color", content="blue"))
        server.call("POST", SESSION, dict(username="admin", password="x"), status=400, code="authentication_disabled")
        server.call("GET", ACCOUNTS, status=403, code="admin_required")
        self.assertFalse(self.file.exists())
        self.assertIn("关闭认证", server.output())

    def test_rejects_unsafe_combinations(self):
        """关闭认证不能与远程访问或令牌同时设置。外部数据库的节点须显式设置相同的密码。"""
        self.fails("不能与 Orbit__AllowRemote=true 同时设置", Orbit__AllowAnonymous="true", Orbit__AllowRemote="true")
        self.fails("不能同时设置角色令牌", Orbit__AllowAnonymous="true", Orbit__AdminToken=secrets.token_hex(24))
        self.fails("使用外部数据库时必须设置 Orbit__AdminToken", Orbit__Provider="PostgreSQL",
                   Orbit__ConnectionString="Host=127.0.0.1;Port=1;Username=orbit;Password=x;Database=orbit")
        self.assertFalse(self.data.exists())


class ApplicationAccountTests(unittest.TestCase):
    """应用用服务账号的账号名和密码接入，权限以授权规则为准。"""

    @classmethod
    def setUpClass(cls):
        data = tempfile.TemporaryDirectory()
        cls.addClassCleanup(data.cleanup)
        cls.node = Node(data.name, "accounts-" + RUN, "accounts")
        cls.addClassCleanup(cls.node.stop)
        cls.node.start()

    def create(self, name):
        body = dict(username=name, kind="service", grants=[
            dict(namespaceId="public", group="*", resource="config", name="app.json", access="read"),
            dict(namespaceId="public", group="*", resource="service", name="orders", access="write")])
        return self.node.call("POST", ACCOUNTS, body, status=201)

    def test_account_and_password(self):
        """账号与密码须属于同一账号。只提交密码的 Bearer 请求仍可使用。"""
        self.node.call("PUT", CONFIGS, dict(key="app.json", content="{}"))
        issued, other = self.create("orders-api"), self.create("stock-api")
        account = ("orders-api", issued["token"])
        self.assertEqual(self.node.get(CONFIGS, dict(key="app.json"), account=account)["content"], "{}")
        self.assertEqual(self.node.get(CONFIGS, dict(key="app.json"), token=issued["token"])["content"], "{}")
        host = dict(service="orders", ip="127.0.0.1", port=8081)
        self.node.call("POST", INSTANCES, host, account=account, status=201)
        self.node.call("POST", INSTANCES, dict(host, service="billing"), account=account, status=403, code="permission_denied")
        self.node.call("PUT", CONFIGS, dict(key="app.json", content="[]"), account=account, status=403)

        rejected = [("stock-api", issued["token"]), ("orders-api", other["token"]), ("admin", issued["token"]),
                    ("ORDERS-API", issued["token"]), ("orders-api", issued["token"] + "x"), ("orders-api", ""), ("", issued["token"])]
        for wrong in rejected:
            with self.subTest(username=wrong[0]):
                problem = self.node.get(CONFIGS, dict(key="app.json"), account=wrong, status=401, code="authentication_required")
                self.assertIn("账号或密码不正确", problem["detail"])
        for header in ("Basic", "Basic ", "Basic %%%", "Basic b3JkZXJz", "Basic " + "QUJD" * 400, "Digest x", ""):
            with self.subTest(header=header[:12]):
                self.node.get(CONFIGS, dict(key="app.json"), headers={"Authorization": header}, token=None, status=401)

        changed = self.node.call("POST", f"{ACCOUNTS}/orders-api/rotate", dict(version=issued["account"]["version"]))
        self.node.get(CONFIGS, dict(key="app.json"), account=account, status=401)
        self.node.get(CONFIGS, dict(key="app.json"), account=("orders-api", changed["token"]))


if __name__ == "__main__":
    unittest.main(verbosity=2)
