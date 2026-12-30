"""构建 Release 后运行 python3 tests/hosting.py。用真实的 Orbit 和示例应用检查配置热更新与自动注册。"""
import json
import os
from pathlib import Path
import signal
import socket
import subprocess
import tempfile
import time
import unittest
from urllib.error import URLError
from urllib.request import ProxyHandler, build_opener

from cluster import Node, RUN, WRITER, eventually
from orbit_http import API, CONFIGS, DISCOVERY, INSTANCES


APP = Path(__file__).resolve().parents[1] / "examples/OrdersApi/bin/Release/net10.0/OrdersApi.dll"


@unittest.skipIf(os.name == "nt", "正常退出依赖 POSIX SIGTERM")
class HostedApplication(unittest.TestCase):
    def setUp(self):
        if not APP.is_file():
            self.fail("缺少 OrdersApi.dll，请先执行 dotnet build Orbit.slnx -c Release")
        data = tempfile.TemporaryDirectory()
        self.addCleanup(data.cleanup)
        self.server = Node(data.name, "hosting-" + RUN, "registry")
        self.addCleanup(self.server.stop)
        self.scope = dict(namespaceId="shop-" + RUN)
        with socket.socket() as sock:
            sock.bind(("127.0.0.1", 0))
            self.port = sock.getsockname()[1]

    def start_server(self, url=None, expire="120000"):
        # 默认租期远长于用例，实例提前消失只能来自主动注销。
        self.server.start(url, Orbit__UnhealthyAfterMs=str(int(expire) // 2), Orbit__ExpireAfterMs=expire,
                          Orbit__NodeTimeoutMs="30000")

    def start(self):
        env = {k: v for k, v in os.environ.items()
               if not k.upper().startswith(("ORBIT", "ASPNETCORE_", "KESTREL__"))}
        env.update(Port=str(self.port), OrbitClient__Endpoints__0=self.server.base, OrbitClient__Token=WRITER,
                   OrbitClient__ClusterId=self.server.cluster, OrbitClient__NamespaceId=self.scope["namespaceId"])
        app = subprocess.Popen([os.environ.get("DOTNET", "dotnet"), str(APP)], cwd=APP.parent, env=env,
                               stdout=subprocess.DEVNULL)
        self.addCleanup(self.kill, app)
        return app

    @staticmethod
    def kill(app):
        if app.poll() is None:
            app.kill()
        app.wait()

    def settings(self):
        try:
            with build_opener(ProxyHandler({})).open(f"http://127.0.0.1:{self.port}/orders/settings", timeout=3) as reply:
                return json.load(reply)
        except (URLError, OSError):
            return None

    def instances(self):
        return self.server.get(DISCOVERY, dict(self.scope, service="orders"))["items"]

    def publish(self, content, form="json"):
        return self.server.call("PUT", CONFIGS, dict(self.scope, key="orders.json", format=form, content=content))

    def expect(self, **values):
        eventually(lambda: self.settings() == values, f"应用没有读到 {values}", timeout=15)

    def test_updates_config_and_follows_host_lifetime(self):
        self.start_server()
        self.publish('{"PageSize": 20}')
        app = self.start()
        self.expect(pageSize=20, notice=None)
        eventually(lambda: [row["port"] for row in self.instances()] == [self.port], "应用启动后没有注册", timeout=15)

        # 每项配置只占一条订阅，宿主构建过程不能重复创建配置源。
        def watchers():
            query = dict(self.scope, kind="config", appId="orders-api")
            return self.server.get(API + "/subscriptions", query)["total"]

        eventually(lambda: watchers() == 1, "配置订阅数量不为 1")
        self.publish("PageSize: 50\nNotice: 夜间维护\n", form="yaml")
        self.expect(pageSize=50, notice="夜间维护")
        self.server.call("DELETE", CONFIGS, dict(self.scope, key="orders.json"), status=204)
        self.expect(pageSize=10, notice=None)

        app.send_signal(signal.SIGTERM)
        self.assertEqual(app.wait(timeout=15), 0)
        self.assertEqual(self.instances(), [], "正常退出后实例仍在列表中")
        eventually(lambda: watchers() == 0, "退出后仍有配置订阅")

    def test_registers_again_after_crash(self):
        """强制结束后在原地址立即重启。旧租约到期后须换成新的注册，期间应用正常提供服务。"""
        self.start_server(expire="6000")
        crashed = self.start()
        eventually(lambda: len(self.instances()) == 1, "应用启动后没有注册", timeout=15)

        def owner():
            return [row["metadata"]["orbit.registration"] for row in self.instances()]

        previous = owner()
        self.kill(crashed)
        self.assertEqual(owner(), previous, "异常退出后旧租约应保留到过期")
        self.start()
        self.expect(pageSize=10, notice=None)
        eventually(lambda: owner() and owner() != previous, "旧租约到期后没有重新注册", timeout=20)

    def test_starts_before_registry_and_recovers(self):
        self.start_server()
        base = self.server.base
        self.server.stop()
        app = self.start()
        self.expect(pageSize=10, notice=None)
        self.assertIsNone(app.poll())

        # 在原地址恢复服务端。应用无须重启即可读到配置并完成注册。
        self.start_server(base)
        self.publish('{"PageSize": 30}')
        self.expect(pageSize=30, notice=None)
        eventually(lambda: len(self.instances()) == 1, "恢复后没有注册", timeout=15)


if __name__ == "__main__":
    unittest.main(verbosity=2)
