"""验证按正文搜索、批量删除和配置说明。使用与 cluster.py 相同的测试库设置，明文和加密两种存储都要得到相同结果。"""
import tempfile
import unittest

from cluster import Node, RUN, READER, WRITER
from orbit_http import API, CONFIGS, HISTORY, NAMESPACES, OVERVIEW
from releases import IMPORT, RELEASES, RESTORE, new_key

LIST = CONFIGS + "/list"
DELETE = CONFIGS + "/delete"
DESCRIBE = CONFIGS + "/description"
EXPORT = CONFIGS + "/export"


class Catalog(unittest.TestCase):
    """两个节点使用明文存储，另一个集群加密正文。每项检查使用独立的命名空间。"""

    @classmethod
    def setUpClass(cls):
        data = tempfile.TemporaryDirectory()
        cls.addClassCleanup(data.cleanup)
        cls.a = Node(data.name, "catalog-" + RUN, "a")
        cls.b = Node(data.name, cls.a.cluster, "b")
        cls.sealed = Node(data.name, "sealed-" + RUN, "sealed")
        for node in (cls.a, cls.b, cls.sealed):
            cls.addClassCleanup(node.stop)
            node.start(**(dict(Orbit__ConfigKeys=new_key()) if node is cls.sealed else {}))

    def search(self, node, ns, token=None, **criteria):
        options = {} if token is None else dict(token=token)
        page = node.get(LIST, dict(ns, **criteria), **options)
        return page["total"], [(item["key"], item["match"]) for item in page["items"]]

    def test_search_body_with_paging_and_line_numbers(self):
        """超过一批的配置也能查全。结果指出行号，区分大小写，特殊字符按原文匹配。"""
        for name, node in (("plain", self.a), ("sealed", self.sealed)):
            with self.subTest(storage=name):
                ns = dict(namespaceId=f"search-{name}-" + RUN)
                items = [dict(key=f"k-{i:03}", group="even" if i % 2 == 0 else "odd",
                              content=f"# 第 {i} 份\r\n  timeout: {i}\r\nend") for i in range(70)]
                node.call("POST", IMPORT, dict(ns, items=items))
                total, rows = self.search(node, ns, content="timeout: 6", pageSize=100)
                self.assertEqual(total, 11)
                self.assertEqual(rows[0], ("k-069", dict(line=2, text="timeout: 69")))
                self.assertEqual(rows[-1], ("k-006", dict(line=2, text="timeout: 6")))
                paged = [self.search(node, ns, content="timeout: 6", page=page, pageSize=4) for page in (1, 2, 3, 4)]
                self.assertEqual([p[0] for p in paged], [11] * 4)
                self.assertEqual([row for p in paged for row in p[1]], rows)
                self.assertEqual(self.search(node, ns, content="timeout: 6", group="odd", key="k-06")[0], 5)
                self.assertEqual(self.search(node, ns, content="Timeout"), (0, []))
                self.assertEqual(self.search(node, ns, content="第 7 份")[1], [("k-007", dict(line=1, text="# 第 7 份"))])
                # 通配符没有特殊含义。没有按正文查找时不返回片段。
                self.assertEqual(self.search(node, ns, content="time%"), (0, []))
                self.assertEqual(self.search(node, ns, content="time_ut"), (0, []))
                self.assertEqual(self.search(node, ns, key="k-007"), (1, [("k-007", None)]))
                node.call("DELETE", CONFIGS, dict(ns, group="odd", key="k-069"), status=204)
                self.assertEqual(self.search(node, ns, content="timeout: 69"), (0, []))
                for bad in (dict(content=""), dict(content="  "), dict(content="a\nb"), dict(content="x" * 201),
                            dict(content="x", deleted="true")):
                    node.get(LIST, dict(ns, **bad), status=400)

    def test_search_reveals_only_readable_bodies(self):
        """只能查看元数据的配置不参与正文搜索，总数也不能透露其中含有这段文字。"""
        for name, node in (("plain", self.a), ("sealed", self.sealed)):
            with self.subTest(storage=name):
                ns = dict(namespaceId=f"scope-{name}-" + RUN)
                for key in ("open", "hidden", "other"):
                    node.call("PUT", CONFIGS, dict(ns, key=key, content="password: secret-value"))
                grant = dict(ns, group="DEFAULT_GROUP", resource="config")
                body = dict(username="finder-" + name, kind="service", grants=[
                    dict(grant, name="open", access="read"), dict(grant, name="hidden", access="metadata")])
                token = node.call("POST", API + "/accounts", body, status=201)["token"]
                self.assertEqual(self.search(node, ns, token=token)[0], 2)
                self.assertEqual(self.search(node, ns, token=token, content="secret-value"),
                                 (1, [("open", dict(line=1, text="password: secret-value"))]))
                self.assertEqual(self.search(node, ns, token=token, content="secret-value", key="hidden"), (0, []))

    def test_delete_batch_is_atomic(self):
        """整批成功或全部保留。修订号过期、重复、缺失、灰度中和没有权限时都不能删掉其中一部分。"""
        ns = dict(namespaceId="remove-" + RUN)
        saved = [self.a.call("PUT", CONFIGS, dict(ns, key=f"k-{i}", content=str(i))) for i in range(4)]
        items = [dict(key=v["key"], group=v["group"], expectedRevision=v["revision"]) for v in saved]
        self.b.call("PUT", CONFIGS, dict(ns, key="k-3", content="changed"))
        self.a.call("POST", DELETE, dict(ns, items=items), status=409, code="config_changed")
        self.assertEqual(self.a.get(LIST, ns)["total"], 4)
        first = items[:2]
        for bad in ([], [dict(first[0], expectedRevision=0)], [dict(key="k-0")], [first[0], first[0]], [None]):
            self.a.call("POST", DELETE, dict(ns, items=bad), status=400)
        self.a.call("POST", DELETE, dict(ns, items=[dict(first[0], namespaceId="other")]), status=400)
        self.a.call("POST", DELETE, dict(ns, items=first), token=READER, status=403)
        canary = self.a.call("POST", RELEASES, dict(ns, key="k-1", content="new", percentage=10,
                                                    expectedRevision=saved[1]["revision"]), token=WRITER)
        route = f"{RELEASES}/{canary['id']}"
        self.a.call("POST", f"{route}/approve?namespaceId={ns['namespaceId']}")
        self.b.call("POST", DELETE, dict(ns, items=first), status=409, code="config_canary_active")
        self.a.call("POST", f"{route}/cancel?namespaceId={ns['namespaceId']}")
        self.assertEqual(self.b.call("POST", DELETE, dict(ns, items=first), token=WRITER), dict(deleted=2))
        self.assertEqual({i["key"] for i in self.a.get(LIST, ns)["items"]}, {"k-2", "k-3"})
        self.assertEqual({i["key"] for i in self.a.get(LIST, dict(ns, deleted="true"))["items"]}, {"k-0", "k-1"})
        self.b.call("POST", DELETE, dict(ns, items=first), status=409, code="config_changed")

    def test_description_survives_changes_but_not_the_namespace(self):
        """说明不产生新版本，发布、删除和找回后保留，随导出、导入和克隆带走。重建同名命名空间后不会残留。"""
        ns, key = dict(namespaceId="notes-" + RUN), dict(namespaceId="notes-" + RUN, key="app")
        self.a.call("PUT", NAMESPACES, ns, status=204)
        first = self.a.call("PUT", CONFIGS, dict(key, content="v1", description="  订单服务的\n超时设置 "))
        row = self.b.get(LIST, ns)["items"][0]
        self.assertEqual((row["description"], row["revision"]), ("订单服务的\n超时设置", first["revision"]))
        reply = self.b.call("PUT", DESCRIBE, dict(key, description="超时与重试"), token=WRITER)
        self.assertEqual(reply, dict(namespaceId=ns["namespaceId"], group="DEFAULT_GROUP", key="app", description="超时与重试"))
        self.assertEqual(self.a.get(CONFIGS, key)["revision"], first["revision"])
        self.assertEqual(len(self.a.get(HISTORY, key)["items"]), 1)
        self.a.call("PUT", DESCRIBE, dict(key, description="x"), token=READER, status=403)
        for bad in (dict(description="长" * 401), dict(description=None), {}):
            self.a.call("PUT", DESCRIBE, dict(key, **bad), status=400)
        self.a.call("PUT", DESCRIBE, dict(key, key="none", description="x"), status=404, code="config_not_found")

        self.a.call("PUT", CONFIGS, dict(key, content="v2"))
        self.b.call("DELETE", CONFIGS, key, status=204)
        self.assertEqual(self.a.get(LIST, dict(ns, deleted="true"))["items"][0]["description"], "超时与重试")
        self.a.call("PUT", DESCRIBE, dict(key, description="x"), status=404)
        self.a.call("POST", RESTORE, dict(key, revision=first["revision"], expectedRevision=0))
        self.assertEqual(self.a.get(OVERVIEW, ns)["configs"][0]["description"], "超时与重试")

        self.a.call("PUT", CONFIGS, dict(key, key="plain", content="none"))
        exported = {item["key"]: item for item in self.a.get(EXPORT, ns)["items"]}
        self.assertEqual(exported["app"]["description"], "超时与重试")
        self.assertNotIn("description", exported["plain"])
        copy = dict(namespaceId="copy-" + RUN)
        self.b.call("POST", IMPORT, dict(copy, items=list(exported.values())))
        self.assertEqual({i["key"]: i["description"] for i in self.a.get(LIST, copy)["items"]},
                         dict(app="超时与重试", plain=""))
        current = self.a.get(CONFIGS, key)
        clone = dict(key, sourceRevision=current["revision"], targetNamespaceId=copy["namespaceId"])
        self.a.call("POST", CONFIGS + "/clone", dict(clone, targetKey="cloned"))
        kept = self.a.call("PUT", CONFIGS, dict(copy, key="kept", content="own", description="自己的说明"))
        self.a.call("POST", CONFIGS + "/clone", dict(clone, targetKey="kept", expectedRevision=kept["revision"]))
        self.assertEqual({i["key"]: i["description"] for i in self.a.get(LIST, copy)["items"]},
                         dict(app="超时与重试", plain="", cloned="超时与重试", kept="自己的说明"))

        self.a.call("PUT", DESCRIBE, dict(key, description=""))
        self.assertEqual(self.a.get(LIST, dict(ns, key="app"))["items"][0]["description"], "")
        self.a.call("PUT", DESCRIBE, dict(key, description="再次填写"))
        rows = self.a.get(LIST, ns)["items"]
        self.a.call("POST", DELETE, dict(ns, items=[dict(key=r["key"], expectedRevision=r["revision"]) for r in rows]))
        self.a.call("DELETE", NAMESPACES, ns, status=204)
        self.a.call("PUT", CONFIGS, dict(key, content="new"))
        self.assertEqual(self.b.get(LIST, ns)["items"][0]["description"], "")

    def test_approval_keeps_descriptions_editable(self):
        """强制审批只约束正文。批量删除必须走申请，说明可以直接修改并留下审计。"""
        ns = dict(namespaceId="strict-" + RUN)
        with tempfile.TemporaryDirectory() as data:
            node = Node(data, "strict-" + RUN, "strict")
            self.addCleanup(node.stop)
            node.start(Orbit__RequireApproval="true")
            submitted = node.call("POST", RELEASES, dict(ns, key="app", content="v1", expectedRevision=0), token=WRITER)
            node.call("POST", f"{RELEASES}/{submitted['id']}/approve?namespaceId={ns['namespaceId']}")
            current = node.get(CONFIGS, dict(ns, key="app"))
            node.call("POST", DELETE, dict(ns, items=[dict(key="app", expectedRevision=current["revision"])]),
                      status=409, code="approval_required")
            node.call("PUT", DESCRIBE, dict(ns, key="app", description="用途"), token=WRITER)
            events = node.get(OVERVIEW, ns)["events"]
            self.assertEqual((events[0]["action"], events[0]["target"]), ("config.describe", "DEFAULT_GROUP/app"))
            node.stop()


if __name__ == "__main__":
    unittest.main(verbosity=2)
