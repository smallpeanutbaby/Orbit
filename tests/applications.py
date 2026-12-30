"""在两个进程和一个隔离集群中验证应用中心。运行前构建 Release，外部数据库仅用测试库。"""

from concurrent.futures import ThreadPoolExecutor
import json
import tempfile
import threading
import unittest

from cluster import Node, READER, RUN, WRITER
from orbit_http import API, CONFIGS, INSTANCES, NAMESPACES, OVERVIEW


APPS = API + "/applications"
ACCOUNTS = API + "/accounts"
RELEASES = CONFIGS + "/releases"


class Applications(unittest.TestCase):
    """复用真实 HTTP 鉴权与事务，按场景分配空间，避免用例执行顺序影响结果。"""

    @classmethod
    def setUpClass(cls):
        data = tempfile.TemporaryDirectory()
        cls.addClassCleanup(data.cleanup)
        cls.a = Node(data.name, "apps-" + RUN, "app-a")
        cls.b = Node(data.name, "apps-" + RUN, "app-b")
        cls.other = Node(data.name, "isolated-" + RUN, "app-c")
        for node in (cls.a, cls.b, cls.other):
            cls.addClassCleanup(node.stop)
            node.start()

    def test_topology_scope_and_non_cascading_delete(self):
        """保护入边和非空空间。移除资料后，原服务、配置、审计仍须保留。"""
        ns = dict(namespaceId="topology")
        profile = dict(ns, code="stock", name="库存", owner="陈晨", version="0.6")
        self.a.call("PUT", NAMESPACES, ns, status=204)
        for token in (READER, WRITER):
            self.a.call("PUT", APPS, profile, token=token, status=403)
        stock = self.a.call("PUT", APPS, profile)
        self.b.call("DELETE", NAMESPACES, ns, status=409, code="namespace_not_empty")
        self.assertIn(ns["namespaceId"], self.b.get(OVERVIEW)["namespaces"])
        self.assertEqual(self.other.get(APPS, ns)["items"], [])
        self.assertEqual(self.other.get(APPS, ns, headers={"X-Orbit-Cluster": self.a.cluster})["items"], [stock])
        service = dict(group="store", service="checkout")
        cfg = dict(group="store", key="theme.json")
        cart = self.b.call("PUT", APPS, dict(profile, code="cart", name="购物车",
                                            dependsOn=["stock"], services=[service], configs=[cfg]))
        edges = [dict(source="cart", target="stock")]
        self.assertEqual(self.a.get(APPS, ns, token=READER), dict(items=[cart, stock], edges=edges))
        self.assertEqual(self.a.get(APPS + "/stock", ns)["dependents"], ["cart"])
        self.a.call("DELETE", APPS + "/stock", dict(ns, expectedState=stock["stateTag"]), status=409, code="application_in_use")
        host = dict(ns, **service, ip="127.0.0.1", port=9100)
        self.a.call("POST", INSTANCES, dict(host, ephemeral=False), status=201)
        current = self.b.call("PUT", CONFIGS, dict(ns, **cfg, content="{}"))
        detail = self.a.get(APPS + "/cart", ns)
        self.assertEqual([h["port"] for h in detail["instances"]], [9100])
        self.assertEqual([c["revision"] for c in detail["configs"]], [current["revision"]])
        self.b.call("DELETE", APPS + "/cart", dict(ns, expectedState=cart["stateTag"]), status=204)
        self.a.call("DELETE", APPS + "/stock", dict(ns, expectedState=stock["stateTag"]), status=204)
        self.assertEqual(self.a.get(CONFIGS, dict(ns, **cfg)), current)
        self.assertEqual(self.b.get(INSTANCES, host)["port"], host["port"])
        self.assertEqual(self.a.get(APPS, ns), dict(items=[], edges=[]))
        events = [r["target"] for r in self.b.get(OVERVIEW, ns)["events"] if r["action"] == "application.delete"]
        self.assertEqual(events, ["stock", "cart"])

    def test_group_filter_metadata_and_service_account_lifecycle(self):
        """按完整键过滤关联和审批。授予元数据权限不能推出正文权限，关联账号不会生成额外授权。"""
        ns = dict(namespaceId="scoped")
        rules = [dict(ns, resource="config", group="blue", name="orders", access="metadata"),
                 dict(ns, resource="service", group="blue", name="checkout", access="read")]
        issued = self.a.call("POST", ACCOUNTS, dict(username="shop-api", kind="service", grants=rules), status=201)
        token = issued["token"]
        private = dict(ns, code="billing", owner="小杨", name="结算")
        self.a.call("PUT", APPS, private)
        services = [dict(group=g, service="checkout") for g in ("blue", "green")]
        configs = [dict(group=g, key="orders") for g in ("blue", "green")]
        profile = dict(private, code="shop", name="商城", services=services, configs=configs,
                       accounts=["shop-api"], dependsOn=["billing"])
        self.a.call("PUT", APPS, profile)
        for i, group in enumerate(("blue", "green", "red")):
            host = dict(ns, group=group, service="checkout", ip="127.0.0.1", port=9200 + i, ephemeral=False)
            self.b.call("POST", INSTANCES, host, status=201)
            key = dict(ns, group=group, key="orders")
            current = self.a.call("PUT", CONFIGS, dict(key, content="secret-stable"))
            self.b.call("POST", RELEASES, dict(key, content="secret-canary", expectedRevision=current["revision"]))
        path = APPS + "/shop"
        full = self.b.get(path, ns)
        self.assertNotIn(token, json.dumps(full))
        self.assertNotIn("secret-", json.dumps(full))
        self.assertEqual(full["accounts"], [dict(username="shop-api", enabled=True, hasCredential=True)])
        for field in ("instances", "configs", "releases"):
            self.assertCountEqual([r["group"] for r in full[field]], ["blue", "green"])
        self.assertFalse(self.a.get(path, ns, token=READER)["accounts"])
        limited = self.a.get(path, ns, token=token)
        for field in ("accounts", "releases", "dependents"):
            self.assertEqual(limited[field], [])
        for field in ("accounts", "dependsOn"):
            self.assertEqual(limited["application"][field], [])
        self.assertEqual(limited["application"]["services"], services[:1])
        self.assertEqual(limited["application"]["configs"], configs[:1])
        self.assertEqual([r["group"] for r in limited["configs"]], ["blue"])
        self.assertEqual([r["group"] for r in limited["instances"]], ["blue"])
        self.b.get(APPS + "/billing", ns, token=token, status=404, code="application_not_found")
        self.b.get(CONFIGS, dict(ns, **configs[0]), token=token, status=403)
        self.b.get(APPS, dict(namespaceId="unrelated"), token=token, status=403)
        self.a.call("POST", ACCOUNTS + "/shop-api/revoke", dict(version=issued["account"]["version"]))
        self.assertFalse(self.b.get(path, ns)["accounts"][0]["hasCredential"])
        self.b.get(path, ns, token=token, status=401)

    def test_ownership_and_edit_races(self):
        """相同服务的并发认领与同一代资料的并发编辑都只允许一个事务成功。"""
        ns = dict(namespaceId="race")
        service = dict(service="api", group="orders")
        profile = dict(ns, code="shop", name="商城", owner="小谭", services=[service])
        barrier = threading.Barrier(2, timeout=8)

        def write(node, form):
            barrier.wait()
            return node.call("PUT", APPS, form, status=None)

        def race(first, second):
            with ThreadPoolExecutor(max_workers=2) as pool:
                statuses = list(pool.map(write, (self.a, self.b), (first, second)))
            self.assertEqual(sorted(statuses), [200, 409])

        race(profile, dict(profile, code="mall"))
        app, = self.a.get(APPS, ns)["items"]
        edit = dict(profile, code=app["code"], expectedState=app["stateTag"])
        race(dict(edit, version="v1"), dict(edit, version="v2"))
        self.b.call("DELETE", APPS + "/" + app["code"], dict(ns, expectedState=app["stateTag"]), status=409, code="application_changed")
        self.assertEqual([row["action"] for row in self.a.get(OVERVIEW, ns)["events"]],
                         ["application.update", "application.create"])

    def test_invalid_binding_does_not_create_application(self):
        """拒绝无效成员、个人账号、跨空间依赖和未知字段，不能遗留应用或隐式空间。"""
        ns = dict(namespaceId="invalid")
        grant = dict(ns, resource="service", group="shop", name="orders", access="read")
        self.a.call("POST", ACCOUNTS, dict(username="human", kind="person", grants=[grant]), status=201)
        profile = dict(ns, code="shop", name="商城", owner="小李")
        for changes in (dict(code=".."), dict(accounts=["human"]), dict(accounts=["unknown"]),
                        dict(dependsOn=["shop"]), dict(configs=[None]), dict(services=[{}]),
                        dict(configs=[dict(group="orders", key="")]), dict(updatedAt=123)):
            self.a.call("PUT", APPS, {**profile, **changes}, status=400)
        self.a.call("PUT", APPS, dict(profile, namespaceId="other", code="dependency"))
        self.a.call("PUT", APPS, dict(profile, dependsOn=["dependency"]), status=409, code="application_dependency_missing")
        self.assertEqual(self.b.get(APPS, ns), dict(items=[], edges=[]))
        self.assertNotIn(ns["namespaceId"], self.b.get(OVERVIEW)["namespaces"])
        self.assertIn("other", self.b.get(OVERVIEW)["namespaces"])


if __name__ == "__main__":
    unittest.main(verbosity=2)
