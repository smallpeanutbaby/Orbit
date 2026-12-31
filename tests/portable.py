"""由 SQLite 按顺序迁移至指定的 PostgreSQL、MySQL、SQL Server 空库。仅使用全新、独占的测试数据库。"""

import os
from pathlib import Path
import subprocess
import tempfile
import unittest

from cluster import DLL, Node, RUN, WRITER
from orbit_http import API, CONFIGS, HISTORY, INSTANCES, OVERVIEW, SERVICES
from releases import CATALOG, IMPORT, RELEASES, new_key


APPLICATIONS = API + "/applications"
QUOTA = CONFIGS + "/quota"
SETTINGS = SERVICES + "/settings"
TARGETS = (("PostgreSQL", "ORBIT_TEST_FRESH_POSTGRES"),
           ("MySQL", "ORBIT_TEST_FRESH_MYSQL"),
           ("SqlServer", "ORBIT_TEST_FRESH_SQLSERVER"))


class PortableRecovery(unittest.TestCase):
    """每次迁移先接收一份快照，再停旧源并用第二份替换，损坏的文件不能导入，最后提升新库并验证下一次写入。"""

    def setUp(self):
        self.assertTrue(DLL.is_file(), "请先构建 Release 宿主")
        self.assertFalse(os.getenv("ORBIT_TEST_PROVIDER"), "不能继承常规集群测试的数据库")
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        self.snapshot = self.root / "shipping.orbit"
        self.options = dict(Orbit__ConfigKeys=new_key(), Orbit__Recovery__Path=str(self.snapshot),
                            Orbit__Recovery__Key=new_key(), Orbit__KeyDirectory=str(self.root / "keys"))
        self.ns = dict(namespaceId="演练-" + RUN)
        self.bulk = dict(namespaceId="批量-" + RUN)
        self.key = dict(self.ns, group="商品中心", key="订单.yaml")
        self.deleted = dict(self.key, key="已撤销")
        self.host = dict(self.ns, service="配送服务", group="发布测试", zone="华北",
                         ip="127.0.0.1", port=9123)
        self.cluster = "portable-" + RUN
        self.versions = []
        self.proposals = []
        self.audit_id = 0

    def node(self, provider):
        node = Node(str(self.root / provider), self.cluster, provider.lower())
        self.addCleanup(node.stop)
        return node

    def command(self, node, action, settings, fails=False):
        """执行真实的离线命令，不在日志中输出数据库连接串或配置密钥。"""
        env = {k: v for k, v in os.environ.items()
               if not k.lower().startswith(("orbit__", "dotnet_orbit__", "aspnetcore_", "kestrel__"))}
        env.update(settings, Orbit__ClusterId=node.cluster, Orbit__Mode="Cluster",
                   Orbit__Recovery__Action=action, Orbit__DataDirectory=node.data,
                   Orbit__UnhealthyAfterMs="1800", Orbit__ExpireAfterMs="4500")
        result = subprocess.run([os.getenv("DOTNET", "dotnet"), str(DLL)], env=env,
                                capture_output=True, timeout=60, cwd=self.root)
        self.assertEqual(result.returncode != 0, fails, result.stderr.decode(errors="replace")[-2200:])
        print(settings["Orbit__Provider"], result.stdout.decode(errors="replace").strip(), flush=True)

    def put(self, node, content):
        revision = self.versions[0]["revision"] if self.versions else 0
        value = node.call("PUT", CONFIGS, dict(self.key, format="yaml", content=content, expectedRevision=revision))
        self.assertEqual(value["content"], content)
        self.assertGreater(value["revision"], revision)
        self.versions.insert(0, value)

    def propose(self, node, provider):
        release = node.call("POST", RELEASES, dict(self.key, content="候选 · " + provider,
                            expectedRevision=self.versions[0]["revision"], percentage=25,
                            targets=dict(ips=["10.0.0.0/8"], labels=dict(region=["hz", "sh"]))), token=WRITER)
        self.assertGreater(release["id"], self.proposals[-1]["id"] if self.proposals else 0)
        self.proposals.append(release)

    def verify_application(self, node):
        """核对应用资料和实际资源、审批记录。配额按 UTF-8 正文字节计算，迁移后仍须拦截超额写入。"""
        detail = node.get(APPLICATIONS + "/shipping", self.ns)
        self.assertEqual(detail["application"], self.application)
        self.assertEqual(detail["instances"], [self.persisted])
        self.assertEqual([cfg["revision"] for cfg in detail["configs"]], [self.versions[0]["revision"]])
        self.assertEqual([r["id"] for r in detail["releases"]], [r["id"] for r in reversed(self.proposals)])
        quota = dict(self.ns, maxKeys=1, maxBytes=512, usedKeys=1, usedBytes=len(self.versions[0]["content"].encode()))
        self.assertEqual(node.get(QUOTA, self.ns), quota)
        node.call("PUT", CONFIGS, dict(self.key, key="越界", content="x"), status=409)
        self.assertEqual(node.get(QUOTA, self.ns), quota)

    def fill(self, node):
        """写入超过一批的记录，以及五份接近 256 KiB 上限的正文。目标库分批写入时不能丢失、错位或截断。"""
        node.call("PUT", API + "/namespaces", dict(self.bulk, description="分批导入"), status=204)
        node.call("POST", IMPORT, dict(self.bulk, items=[dict(key=f"item-{i:03}", content=f"第 {i} 项") for i in range(97)]))
        for i in range(5):
            node.call("PUT", CONFIGS, dict(self.bulk, key=f"large-{i}", content=("配置\n" * 35_000, "a'b\\" * 60_000)[i % 2]))
        self.filled = self.read_filled(node)

    def read_filled(self, node):
        keys = [f"item-{i:03}" for i in range(97)] + [f"large-{i}" for i in range(5)]
        return {key: node.get(HISTORY, dict(self.bulk, key=key))["items"] for key in keys}

    def verify(self, node, provider):
        """检查正文、修订与时间戳、删除标记、待审正文、持久实例和审计编号。"""
        overview = node.get(OVERVIEW, self.ns)
        self.assertEqual(overview["provider"].lower(), provider.lower())
        self.assertEqual(overview["clusterId"], self.cluster)
        self.assertEqual(node.get(CONFIGS, self.key), self.versions[0])
        self.verify_application(node)
        self.assertEqual(node.get(HISTORY, self.key)["items"], self.versions)
        node.get(CONFIGS, self.deleted, status=404)
        self.assertEqual(node.get(HISTORY, self.deleted)["items"], [self.old])
        self.assertEqual(node.get(CATALOG, dict(self.ns, deleted="true"))["items"], [self.tombstone])
        self.assertEqual(node.get(INSTANCES, self.host), self.persisted)
        node.get(INSTANCES, dict(self.host, port=9124), status=404)
        self.assertEqual(node.get(SETTINGS, self.settings), self.settings)
        for release in self.proposals:
            self.assertEqual(node.get(f"{RELEASES}/{release['id']}", self.ns), release)
        latest = node.get(API + "/audit", self.ns)["items"][0]["id"]
        self.assertEqual(latest, self.audit_id)
        self.assertEqual(self.read_filled(node), self.filled)
        print(provider, "读取已验证，稳定版、删除标记、审批、应用、配额及持久实例均保持一致", flush=True)

    def test_portable_recovery(self):
        targets = [(provider, name) for provider, name in TARGETS if os.getenv(name)]
        if not targets:
            self.skipTest("需显式指定独占的 PostgreSQL、MySQL 或 SQL Server 测试空库")
        source = self.node("SQLite")
        settings = dict(self.options, Orbit__Provider="SQLite")
        source.start(**settings)
        self.put(source, "开关: 是\r\n金额: 35\r\n")
        self.put(source, "开关: 否\n金额: 28\n")
        self.old = source.call("PUT", CONFIGS, dict(self.deleted, content="历史记录，确认可读"))
        source.call("DELETE", CONFIGS, dict(self.deleted, expectedRevision=self.old["revision"]), status=204)
        self.tombstone = source.get(CATALOG, dict(self.ns, deleted="true"))["items"][0]
        self.persisted = source.call("POST", INSTANCES, dict(self.host, ephemeral=False, weight=2.5,
                                     metadata={"班次": "一班 & 二班"}), status=201)
        self.settings = source.call("PUT", SETTINGS, dict(self.ns, group=self.host["group"], service=self.host["service"],
                                    protectThreshold=0.35, description="配送 · 华东"))
        self.propose(source, "SQLite")
        self.application = source.call("PUT", APPLICATIONS, dict(self.ns, code="shipping", name="配送中心",
            owner="李敏", services=[dict(group=self.host["group"], service=self.host["service"])],
            configs=[dict(group=self.key["group"], key=self.key["key"])]))
        source.call("PUT", QUOTA, dict(self.ns, maxKeys=1, maxBytes=512))
        self.verify_application(source)
        source.call("POST", INSTANCES, dict(self.host, port=9124, ephemeral=True), status=201)
        self.audit_id = source.get(API + "/audit", self.ns)["items"][0]["id"]
        self.fill(source)
        for provider, variable in targets:
            self.command(source, "backup", settings)
            target, fresh = self.node(provider), dict(self.options, Orbit__Provider=provider, Orbit__ConnectionString=os.environ[variable])
            self.command(target, "restore", fresh)
            self.put(source, "第二份快照: " + provider + "\n")
            self.audit_id = source.get(API + "/audit", self.ns)["items"][0]["id"]
            source.stop()
            self.command(source, "backup", settings)
            complete = self.snapshot.read_bytes()
            self.assertNotIn("商品中心".encode(), complete)
            self.snapshot.write_bytes(complete[:-9])
            self.command(target, "restore", fresh, fails=True)
            self.snapshot.write_bytes(complete)
            settings = fresh
            self.command(target, "restore", settings)
            self.command(target, "restore", settings)
            self.command(target, "promote", settings)
            target.start(**settings)
            self.verify(target, provider)
            self.put(target, "当前数据库: " + provider + "\n状态: 已切换\n")
            self.assertGreater(self.versions[0]["revision"], self.tombstone["revision"])
            self.propose(target, provider)
            newest = target.get(API + "/audit", self.ns)["items"][0]["id"]
            self.assertGreater(newest, self.audit_id)
            self.audit_id = newest
            self.verify(target, provider)
            print(provider, "写入已验证，配置修订、审批和审计编号均正常递增", flush=True)
            source = target


if __name__ == "__main__":
    unittest.main(verbosity=2)
