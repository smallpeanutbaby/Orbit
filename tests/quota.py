"""在共享数据库上的多个真实节点验证配置配额与跨命名空间克隆。使用与 cluster.py 相同的测试库设置。"""
from concurrent.futures import ThreadPoolExecutor
import tempfile
import unittest

from cluster import Node, RUN, WRITER, READER
from orbit_http import API, CONFIGS, HISTORY, NAMESPACES, OVERVIEW
from releases import IMPORT, RELEASES, RESTORE, new_key

QUOTA = CONFIGS + "/quota"
CLONE = CONFIGS + "/clone"


class ConfigurationLimits(unittest.TestCase):
    """两个直发节点共用一组密钥，另一个独立集群要求审批。每项检查使用独立的命名空间。"""

    @classmethod
    def setUpClass(cls):
        data = tempfile.TemporaryDirectory()
        cls.addClassCleanup(data.cleanup)
        cls.a = Node(data.name, "quota-" + RUN, "a")
        cls.b = Node(data.name, cls.a.cluster, "b")
        cls.review = Node(data.name, "review-" + RUN, "review")
        keys = new_key()
        for node in (cls.a, cls.b, cls.review):
            cls.addClassCleanup(node.stop)
            node.start(Orbit__ConfigKeys=keys, Orbit__RequireApproval=str(node is cls.review).lower())

    def test_count_existing_encrypted_values_and_restore(self):
        """超过一批的现有密文按当前 UTF-8 原文计量。空正文占键，历史、删除标记、密文填充不计费。"""
        ns = dict(namespaceId="encrypted-" + RUN)
        text = "订单📦\r\n"
        size = len(text.encode())
        self.a.call("POST", IMPORT, dict(ns, items=[dict(key=f"k-{i}", content=text) for i in range(34)]))
        key = dict(ns, key="k-0")
        first = self.a.get(CONFIGS, key)
        self.b.call("PUT", CONFIGS, dict(key, content=""))
        initial = self.a.get(QUOTA, ns)
        self.assertEqual((initial["usedKeys"], initial["usedBytes"]), (34, 33 * size))
        cap = dict(ns, maxKeys=34, maxBytes=33 * size)
        self.b.call("PUT", QUOTA, dict(cap, maxKeys=33), status=409, code="quota_exceeded")
        self.b.call("PUT", QUOTA, dict(cap, maxBytes=33 * size - 1), status=409, code="quota_exceeded")
        self.assertEqual(self.a.get(QUOTA, ns), initial)
        self.assertEqual(self.a.call("PUT", QUOTA, cap), dict(cap, usedKeys=34, usedBytes=33 * size))
        self.b.call("PUT", CONFIGS, dict(key, content="x"), status=409, code="quota_exceeded")
        self.a.call("PUT", CONFIGS, dict(key, key="new", content=""), status=409, code="quota_exceeded")
        self.b.call("DELETE", CONFIGS, key, status=204)
        restore = dict(key, revision=first["revision"], expectedRevision=0)
        self.a.call("POST", RESTORE, restore, status=409, code="quota_exceeded")
        self.assertEqual(self.b.get(QUOTA, ns), dict(cap, usedKeys=33, usedBytes=33 * size))
        self.b.call("DELETE", CONFIGS, dict(key, key="k-1"), status=204)
        self.assertEqual(self.a.call("POST", RESTORE, restore)["content"], text)
        self.a.call("PUT", QUOTA, dict(ns, maxKeys=0, maxBytes=0))
        self.assertEqual(self.b.get(QUOTA, ns), dict(ns, maxKeys=0, maxBytes=0, usedKeys=33, usedBytes=33 * size))

    def test_validate_and_clear_namespace(self):
        """只有管理员能取得用量或改限额。删除显式空间后重新创建不会继承旧限额。"""
        ns = dict(namespaceId="empty-" + RUN)
        quota = dict(ns, maxKeys=10, maxBytes=20)
        self.a.call("PUT", NAMESPACES, ns, status=204)
        for token in (WRITER, READER):
            self.a.get(QUOTA, ns, token=token, status=403)
            self.b.call("PUT", QUOTA, quota, token=token, status=403)
        for invalid in [dict(ns, maxKeys=5), dict(quota, maxKeys=-1), dict(quota, maxBytes=2**53)]:
            self.b.call("PUT", QUOTA, invalid, status=400)
        self.a.call("PUT", QUOTA, quota)
        self.b.call("DELETE", NAMESPACES, ns, status=204)
        self.a.call("PUT", NAMESPACES, ns, status=204)
        self.assertEqual(self.b.get(QUOTA, ns), dict(ns, maxKeys=0, maxBytes=0, usedKeys=0, usedBytes=0))

    def test_atomic_import_and_concurrent_writers(self):
        """批量操作回滚用量、内容和审计。两个节点竞争同一剩余名额时，只有一个事务可以提交。"""
        ns = dict(namespaceId="batch-" + RUN)
        cap = dict(ns, maxKeys=1, maxBytes=4)
        self.a.call("PUT", QUOTA, cap)
        items = [dict(key=key, content="1234") for key in ("left", "right")]
        self.b.call("POST", IMPORT, dict(ns, items=items), status=409)
        self.assertEqual(self.a.get(QUOTA, ns), dict(cap, usedKeys=0, usedBytes=0))
        self.assertEqual([e["action"] for e in self.b.get(OVERVIEW, ns)["events"]], ["config.quota"])
        for item in items:
            self.a.get(CONFIGS, dict(ns, key=item["key"]), status=404)
        with ThreadPoolExecutor(max_workers=2) as pool:
            result = list(pool.map(lambda node, item: node.call("PUT", CONFIGS, dict(ns, **item), status=None),
                                   [self.a, self.b], items))
        self.assertEqual(sorted(result), [200, 409])
        self.assertEqual(self.b.get(QUOTA, ns), dict(cap, usedKeys=1, usedBytes=4))
        self.assertEqual(self.review.get(QUOTA, ns), dict(ns, maxKeys=0, maxBytes=0, usedKeys=0, usedBytes=0))

    def test_clone_permissions_versions_and_limits(self):
        """要求读取源正文和写入目标。克隆按源修订、目标基线和目标容量校验，保留两边独立的历史。"""
        source = dict(namespaceId="dev-" + RUN, group="payments", key="gateway")
        target = dict(namespaceId="prod-" + RUN, group="retail", key="route")
        src = self.a.call("PUT", CONFIGS, dict(source, content='{"status":"新"}', format="json"))
        copy = dict(source, targetNamespaceId=target["namespaceId"], targetGroup=target["group"],
                    targetKey=target["key"], sourceRevision=src["revision"])
        read = dict(namespaceId=source["namespaceId"], group=source["group"], name=source["key"],
                    resource="config", access="read")
        write = dict(namespaceId=target["namespaceId"], group=target["group"], name=target["key"],
                     resource="config", access="write")

        def token(name, grants):
            body = dict(username=name, grants=grants, kind="service")
            return self.a.call("POST", API + "/accounts", body, status=201)["token"]

        for denied in [token("meta", [dict(read, access="metadata"), write]), token("write", [write]),
                       token("other", [read, dict(write, name="other")])]:
            self.b.call("POST", CLONE, copy, token=denied, status=403)
        caller = token("robot", [read, write])
        self.a.call("POST", CLONE, dict(copy, key="missing"), status=404, code="config_not_found")
        self.a.call("POST", CLONE, dict(copy, sourceRevision=0), status=400)
        self.a.call("POST", CLONE, dict(source, targetNamespaceId=source["namespaceId"],
                                        sourceRevision=src["revision"]), status=400)
        cap = dict(namespaceId=target["namespaceId"], maxKeys=1, maxBytes=1)
        self.a.call("PUT", QUOTA, cap)
        self.b.call("POST", CLONE, copy, token=caller, status=409, code="quota_exceeded")
        self.a.get(CONFIGS, target, status=404)
        self.a.call("PUT", QUOTA, dict(cap, maxBytes=100))
        result = self.b.call("POST", CLONE, copy, token=caller)
        saved = self.a.get(CONFIGS, target)
        self.assertEqual(result, dict(revision=saved["revision"], approvalId=0))
        self.assertEqual((saved["format"], saved["content"]), ("json", src["content"]))
        self.b.call("POST", CLONE, copy, token=caller, status=409, code="config_changed")
        src2 = self.a.call("PUT", CONFIGS, dict(source, content="new"))
        update = dict(copy, expectedRevision=saved["revision"])
        self.b.call("POST", CLONE, update, token=caller, status=409, code="config_changed")
        update["sourceRevision"] = src2["revision"]
        self.a.call("POST", CLONE, update, token=caller)
        self.b.call("POST", CLONE, update, token=caller, status=409)
        self.assertEqual([v["content"] for v in self.b.get(HISTORY, target)["items"]], ["new", saved["content"]])
        self.assertEqual(self.a.get(QUOTA, dict(namespaceId=target["namespaceId"]))["usedBytes"], 3)
        events = self.a.get(OVERVIEW, dict(namespaceId=target["namespaceId"]))["events"]
        self.assertEqual([e["actor"] for e in events if e["action"] == "config.clone"], ["robot", "robot"])

    def test_clone_requires_approval_and_rechecks_limits(self):
        """强制审批时克隆只生成申请。待审项不预留容量，复核时必须再次检查目标可用容量。"""
        ns = "review-source-" + RUN
        dst = "review-target-" + RUN
        source = dict(namespaceId=ns, key="key", group="admin")
        target = dict(source, namespaceId=dst)
        proposal = self.review.call("POST", RELEASES, dict(source, content="1234", expectedRevision=0), token=WRITER)

        def approve(space, number, **options):
            return self.review.call("POST", f"{RELEASES}/{number}/approve?namespaceId={space}", **options)

        approve(ns, proposal["id"])
        rev = self.review.get(CONFIGS, source)["revision"]
        copy = dict(source, targetNamespaceId=dst, sourceRevision=rev)
        cap = dict(namespaceId=dst, maxKeys=1, maxBytes=3)
        self.review.call("PUT", QUOTA, cap)
        self.review.call("POST", CLONE, copy, token=WRITER, status=409, code="quota_exceeded")
        self.review.call("PUT", QUOTA, dict(cap, maxBytes=4))
        result = self.review.call("POST", CLONE, copy, token=WRITER)
        self.assertEqual(result["revision"], 0)
        self.assertGreater(result["approvalId"], 0)
        self.review.get(CONFIGS, target, status=404)
        self.assertEqual(self.review.call("PUT", QUOTA, cap)["usedKeys"], 0)
        approve(dst, result["approvalId"], status=409, code="quota_exceeded")
        self.review.get(CONFIGS, target, status=404)
        self.review.call("PUT", QUOTA, dict(cap, maxBytes=4))
        self.assertEqual(approve(dst, result["approvalId"])["status"], "published")
        self.assertEqual(self.review.get(CONFIGS, target)["content"], "1234")
        self.assertEqual(self.review.get(QUOTA, dict(namespaceId=dst))["usedBytes"], 4)


if __name__ == "__main__":
    unittest.main(verbosity=2)
