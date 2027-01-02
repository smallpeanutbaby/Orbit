"""使用两份临时数据库演练快照传递、损坏回滚、停主、提升与恢复后写入。"""
from contextlib import closing
import os
from pathlib import Path
import sqlite3
import subprocess
import tempfile
import time
import unittest

from cluster import DLL, Node, RUN, WRITER, eventually
from orbit_http import API, CONFIGS, HISTORY, INSTANCES, OVERVIEW, SERVICES
from releases import new_key, RELEASES


class Recovery(unittest.TestCase):
    def setUp(self):
        # 灾备演练只允许使用本次测试创建的本地目录，不读取外部数据库环境变量。
        self.assertFalse(os.getenv("ORBIT_TEST_PROVIDER"), "恢复测试仅使用临时 SQLite 库")
        work = tempfile.TemporaryDirectory()
        self.addCleanup(work.cleanup)
        root = Path(work.name)
        self.ship = root / "offsite" / "latest.orbit"
        self.primary = Node(str(root / "primary"), "backup-" + RUN, "primary")
        self.standby = Node(str(root / "standby"), self.primary.cluster, "secondary")
        self.addCleanup(self.primary.stop)
        self.addCleanup(self.standby.stop)
        self.settings = dict(Orbit__ConfigKeys=new_key(), Orbit__Recovery__Path=str(self.ship),
                             Orbit__Recovery__Key=new_key())

    def command(self, node, action, *, fails=False, **overrides):
        env = {k: v for k, v in os.environ.items() if not k.lower().startswith(("orbit__", "dotnet_orbit__", "aspnetcore_", "kestrel__"))}
        env.update(self.settings, Orbit__ClusterId=node.cluster, Orbit__Mode="Cluster",
                   Orbit__Recovery__Action=action, Orbit__DataDirectory=node.data,
                   Orbit__UnhealthyAfterMs="1800", Orbit__ExpireAfterMs="4500")
        env.update(overrides)
        result = subprocess.run([os.getenv("DOTNET", "dotnet"), str(DLL)], env=env,
                                capture_output=True, timeout=25, cwd=self.ship.parent.parent)
        self.assertEqual(result.returncode != 0, fails, result.stderr.decode()[-2000:])
        return result.stdout.decode()

    def test_recovery(self):
        source, replica = self.primary, self.standby
        source.start(**self.settings)
        key = dict(key="shipping.yaml")
        body = dict(key, format="yaml", content="enabled: true")
        first = source.call("PUT", CONFIGS, body)
        source.call("PUT", CONFIGS, dict(key="obsolete", content="delete after backup"))
        host = dict(service="shipping", ip="127.0.0.1", port=9020)
        source.call("POST", INSTANCES, dict(host, ephemeral=False, weight=2.5), status=201)
        source.call("POST", INSTANCES, dict(host, port=9021), status=201)
        source.call("PUT", SERVICES + "/settings", dict(service="shipping", protectThreshold=0.4))
        source.call("POST", INSTANCES + "/batch", dict(action="override", items=[dict(host, port=9021, weight=0)]))
        role = source.call("POST", API + "/roles", dict(name="auditor", description="只读审计",
                           grants=[dict(namespaceId="public", group="*", resource="config", name="*", access="read")]), status=201)
        source.call("POST", API + "/accounts", dict(username="audit", kind="service", roles=["auditor"]), status=201)
        self.command(source, "backup")
        self.assertNotIn(b"shipping.yaml", self.ship.read_bytes())
        self.command(replica, "restore", fails=True, Orbit__Recovery__Key=new_key())
        self.command(replica, "restore", fails=True, Orbit__ConfigKeys=new_key())
        self.command(replica, "restore")
        self.command(replica, "restore")  # 同一水位允许重复投递
        self.command(source, "restore", fails=True)
        self.command(replica, "serve", fails=True)
        updated = source.call("PUT", CONFIGS, dict(body, content="enabled: false", expectedRevision=first["revision"]))
        source.call("DELETE", CONFIGS, dict(key="obsolete"), status=204)
        proposal = source.call("POST", RELEASES, dict(body, expectedRevision=updated["revision"]), token=WRITER)
        self.command(source, "backup")
        good = self.ship.read_bytes()
        self.ship.write_bytes(good[:-9])
        self.command(replica, "restore", fails=True)
        with closing(sqlite3.connect(Path(replica.data) / "orbit.db")) as db:
            self.assertEqual(db.execute("SELECT COUNT(*) FROM orbit_versions WHERE live=1").fetchone()[0], 2)
        self.ship.write_bytes(good)
        self.command(replica, "restore")
        self.command(replica, "promote", fails=True, Orbit__ConfigKeys=new_key())
        self.command(replica, "promote", fails=True, Orbit__ExpireAfterMs="9000")
        source.stop(crash=True)
        started = time.monotonic()
        self.command(replica, "promote")
        replica.start(**self.settings)
        self.assertEqual(replica.get(CONFIGS, key), updated)
        self.assertEqual(replica.get(HISTORY, key)["items"], [updated, first])
        replica.get(CONFIGS, dict(key="obsolete"), status=404)
        self.assertEqual(replica.get(INSTANCES, host)["weight"], 2.5)
        replica.get(INSTANCES, dict(host, port=9021), status=404)
        self.assertEqual(replica.get(SERVICES + "/settings", dict(service="shipping"))["protectThreshold"], 0.4)
        # 临时实例不进入备份，它的运维设置会保留，切换后重新注册时生效。
        self.assertEqual(replica.call("POST", INSTANCES, dict(host, port=9021), status=201)["weight"], 0)
        self.assertEqual(len(replica.get(OVERVIEW)["nodes"]), 1)
        restored = replica.get(API + "/accounts")["items"][0]
        self.assertEqual((restored["username"], restored["roles"], restored["roleGrants"]), ("audit", ["auditor"], role["grants"]))
        self.assertEqual(replica.get(API + "/roles")["items"], [dict(role, accounts=["audit"])])
        self.assertEqual(replica.get(RELEASES)["items"][0]["id"], proposal["id"])
        written = replica.call("PUT", CONFIGS, dict(key="after-cutover", content="ok"))
        self.assertGreater(written["revision"], updated["revision"])
        print(f"从停止旧主到新库恢复读写 {time.monotonic() - started:.2f} 秒", flush=True)
        self.command(replica, "restore", fails=True)

    def test_periodic_and_offline_lease(self):
        source = self.primary
        source.start(**self.settings, Orbit__Recovery__IntervalSeconds="1")
        eventually(self.ship.exists, "未生成快照", timeout=15)
        previous = self.ship.stat().st_mtime_ns
        eventually(lambda: self.ship.stat().st_mtime_ns > previous, "快照未更新", timeout=15)
        lease = dict(Orbit__ExpireAfterMs="8100")
        self.command(source, "lease", fails=True, **lease)
        source.stop()
        self.command(source, "lease", **lease)
        source.start(**self.settings, **lease)
        self.assertEqual(source.get(API + "/audit")["items"][0]["action"], "cluster.lease")


if __name__ == "__main__":
    unittest.main(verbosity=2)
