"""启动共享测试数据库的三个真实节点，验证账号授权、撤销与审计。运行前构建 Release。"""

from concurrent.futures import ThreadPoolExecutor
from http.cookiejar import CookieJar
import json
import os
from pathlib import Path
import sqlite3
import tempfile
import unittest

from cluster import Node, RUN, WRITER, READER
from streams import connect, receive
from orbit_http import (
    API, CONFIGS, DISCOVERY, HEARTBEAT, HISTORY, INSTANCES, NAMESPACES,
    OVERVIEW, SERVICES, SESSION, WATCH,
)


ACCOUNTS = API + "/accounts"
ROLES = API + "/roles"
TEAM = "team-" + RUN
SCOPE = dict(namespaceId=TEAM, group="shop")
KEY = dict(SCOPE, key="orders")
GRANT = dict(SCOPE, resource="config", name="orders", access="write")


STREAM = CONFIGS + "/stream"


class IdentityTests(unittest.TestCase):
    """账号与业务键随每次运行变化，适配临时 SQLite 和显式选择的专用测试库。"""

    @classmethod
    def setUpClass(cls):
        cls.data = tempfile.TemporaryDirectory()
        cls.addClassCleanup(cls.data.cleanup)
        cls.primary = Node(cls.data.name, "identity-" + RUN, "primary")
        cls.peer = Node(cls.data.name, "identity-" + RUN, "peer")
        cls.other = Node(cls.data.name, "remote-" + RUN, "other")
        for node in (cls.primary, cls.peer, cls.other):
            cls.addClassCleanup(node.stop)
            node.start()

    def create(self, name, grants, kind="person"):
        body = dict(username=name, kind=kind, grants=grants)
        result = self.primary.call("POST", ACCOUNTS, body, status=201)
        self.assertEqual(result["account"]["grants"], grants)
        self.assertTrue(result["account"]["hasCredential"])
        self.assertNotIn(result["token"], json.dumps(self.peer.get(ACCOUNTS)))
        return result["account"], result["token"]

    def test_grants_and_audit(self):
        """逐键授权同时覆盖正文、历史、监听、概览、跨集群选择和审计。"""
        name = "alice"
        meta = dict(GRANT, name="prices", access="metadata")
        account, token = self.create(name, [GRANT, meta])
        for caller in (token, READER, WRITER):
            self.peer.get(ACCOUNTS, token=caller, status=403, code="admin_required")
            self.peer.call("POST", ACCOUNTS, account, token=caller, status=403)
            self.peer.call("PUT", NAMESPACES, dict(namespaceId=TEAM), token=caller, status=403)
        self.peer.get(OVERVIEW, dict(namespaceId="public"), token=token, status=403, code="permission_denied")
        self.peer.get(OVERVIEW, token=token, headers={"X-Orbit-Cluster": self.other.cluster}, status=403, code="admin_required")
        self.other.get(OVERVIEW, token=token, status=401, code="authentication_required")

        price = dict(KEY, key="prices")
        self.primary.call("PUT", CONFIGS, dict(price, content="hidden"))
        self.primary.call("PUT", CONFIGS, dict(KEY, key="internal", content="hidden"))
        self.peer.call("PUT", CONFIGS, dict(KEY, content="published"), token=token)
        self.assertEqual(self.primary.get(CONFIGS, KEY, token=token)["content"], "published")
        for hidden in (price, dict(KEY, group="dev"), dict(KEY, namespaceId="public"), dict(KEY, key="internal")):
            self.peer.get(CONFIGS, hidden, token=token, status=403)
            self.peer.get(HISTORY, hidden, token=token, status=403)
            self.peer.call("DELETE", CONFIGS, hidden, token=token, status=403)
            self.peer.call("POST", WATCH, dict(items=[KEY, hidden], timeoutMs=500), token=token, status=403)

        view = self.primary.get(OVERVIEW, token=token)
        self.assertEqual((view["username"], view["role"], view["namespaces"]), (name, "writer", [TEAM]))
        self.assertEqual({item["key"] for item in view["configs"]}, {"orders", "prices"})
        self.assertTrue(all("content" not in item for item in view["configs"]))
        self.assertFalse(view["events"] or view["nodes"] or view["instances"])
        events = self.primary.get(OVERVIEW, dict(namespaceId=TEAM))["events"]
        self.assertTrue(any(e["actor"] == name and e["action"] == "config.publish" for e in events))
        if not os.environ.get("ORBIT_TEST_PROVIDER"):
            with sqlite3.connect(Path(self.data.name) / "orbit.db") as db:
                row = db.execute("SELECT token_hash,profile FROM orbit_accounts WHERE username=?", (name,)).fetchone()
                self.assertNotIn(token, "".join(row))

    def test_service_scope_and_paging(self):
        """服务账号仅允许令牌调用，先授权再分页，越权心跳不能改变租约。"""
        grants = [dict(GRANT, resource="service", name=name) for name in ("orders", "stock")]
        _, token = self.create("job", grants, "service")
        self.peer.call("POST", SESSION, dict(username="job", password=token), cookies=CookieJar(), status=401, code="invalid_credentials")
        host = dict(SCOPE, service="orders", ip="127.0.0.1", port=9200)
        denied = dict(host, service="billing")
        self.primary.call("POST", INSTANCES, dict(denied, ephemeral=False), status=201)
        for name, port in (("orders", 9200), ("orders", 9201), ("stock", 9202)):
            self.peer.call("POST", INSTANCES, dict(host, service=name, port=port, ephemeral=False),
                           token=token, status=201)
        for page, expected in ((1, ["orders"]), (2, ["stock"]), (3, [])):
            result = self.primary.get(SERVICES, dict(SCOPE, page=page, pageSize=1), token=token)
            self.assertEqual(result, dict(total=2, items=expected))
        self.assertEqual(self.primary.get(SERVICES, SCOPE)["total"], 3)
        self.primary.get(SERVICES, dict(SCOPE, group="elsewhere"), token=token, status=403)
        self.primary.get(DISCOVERY, dict(SCOPE, service="billing"), token=token, status=403)
        for method in ("GET", "POST", "PATCH", "DELETE"):
            self.peer.call(method, INSTANCES, denied, token=token, status=403)
        self.peer.call("POST", HEARTBEAT, denied, token=token, status=403)
        self.primary.get(CONFIGS, KEY, token=token, status=403)
        self.assertEqual(len(self.peer.get(OVERVIEW, token=token)["instances"]), 3)

    def test_ticket_versions_and_revocation(self):
        """另一节点更新授权、轮换、禁用和撤销后，先前登录的浏览器均须重新认证。"""
        name = "bob"
        route = ACCOUNTS + "/" + name
        account, token = self.create(name, [GRANT])
        browser = CookieJar()

        def login(secret):
            return self.primary.call("POST", SESSION, dict(username=name, password=secret), cookies=browser)

        self.assertEqual(login(token)["role"], "writer")
        self.primary.get(OVERVIEW, cookies=browser)
        readonly = dict(version=account["version"], enabled=True, grants=[dict(GRANT, access="read")])
        updated = self.peer.call("PUT", route, readonly)
        self.primary.get(OVERVIEW, cookies=browser, status=401, code="authentication_required")
        self.primary.call("PUT", CONFIGS, dict(KEY, content="denied"), token=token, status=403)
        self.primary.call("PUT", route, readonly, status=409, code="account_changed")
        self.assertEqual(login(token)["role"], "reader")
        rotated = self.peer.call("POST", route + "/rotate", dict(version=updated["version"]))
        self.primary.get(OVERVIEW, cookies=browser, status=401)
        self.primary.get(OVERVIEW, token=token, status=401)
        login(rotated["token"])
        disabled = self.peer.call("PUT", route, dict(readonly, enabled=False, version=rotated["account"]["version"]))
        self.primary.get(OVERVIEW, cookies=browser, status=401)
        self.peer.call("POST", route + "/rotate", dict(version=disabled["version"]), status=409, code="account_disabled")
        enabled = self.primary.call("PUT", route, dict(readonly, version=disabled["version"]))
        self.assertFalse(enabled["hasCredential"])
        self.peer.get(OVERVIEW, token=rotated["token"], status=401)
        issued = self.primary.call("POST", route + "/rotate", dict(version=enabled["version"]))
        login(issued["token"])
        self.peer.call("POST", route + "/revoke", dict(version=issued["account"]["version"]))
        self.primary.get(OVERVIEW, cookies=browser, status=401)
        self.primary.get(OVERVIEW, token=issued["token"], status=401)
        events = self.primary.get(OVERVIEW)["events"]
        actions = {e["action"] for e in events if e["actor"] == "admin" and e["target"] == name}
        self.assertTrue({"account.create", "account.update", "account.disable", "account.rotate", "account.revoke"} <= actions)

    def test_roles_change_every_bound_account(self):
        """修改角色后，另一节点上的查询、写入、浏览器会话和长连接都按新权限执行。绑定期间不能删除角色。"""
        def account(name):
            return next(item for item in self.peer.get(ACCOUNTS)["items"] if item["username"] == name)

        editor = dict(name="orders-editor", description=" 订单配置维护 ", grants=[GRANT])
        for caller in (READER, WRITER):
            self.primary.get(ROLES, token=caller, status=403, code="admin_required")
            self.primary.call("POST", ROLES, editor, token=caller, status=403)
        role = self.primary.call("POST", ROLES, editor, status=201)
        self.assertEqual((role["description"], role["grants"]), ("订单配置维护", [GRANT]))
        self.peer.call("POST", ROLES, editor, status=409, code="role_exists")
        for bad in (dict(editor, name="Bad"), dict(editor, name="admin"), dict(editor, name="none", grants=[]),
                    dict(editor, name="none", grants=[dict(GRANT, access="admin")])):
            self.primary.call("POST", ROLES, bad, status=400)
        viewer = self.peer.call("POST", ROLES, dict(name="prices-viewer", grants=[dict(GRANT, name="prices", access="read")]), status=201)

        people = {}
        for name, extra in (("mia", dict(roles=["orders-editor"])),
                            ("noah", dict(roles=["orders-editor", "prices-viewer"], grants=[dict(GRANT, name="notes")]))):
            issued = self.primary.call("POST", ACCOUNTS, dict(username=name, kind="person", **extra), status=201)
            self.assertEqual(issued["account"]["roles"], extra["roles"])
            self.assertIn(GRANT, issued["account"]["roleGrants"])
            people[name] = issued["token"]
        self.primary.call("POST", ACCOUNTS, dict(username="eve", kind="person", roles=["missing"]), status=404, code="role_not_found")
        self.primary.call("POST", ACCOUNTS, dict(username="eve", kind="person", roles=[]), status=400)
        self.assertNotIn("eve", {item["username"] for item in self.primary.get(ACCOUNTS)["items"]})
        used = {item["name"]: item["accounts"] for item in self.peer.get(ROLES)["items"]}
        self.assertEqual((used["orders-editor"], used["prices-viewer"]), (["mia", "noah"], ["noah"]))

        self.peer.call("PUT", CONFIGS, dict(KEY, content="by role"), token=people["mia"])
        self.primary.call("PUT", CONFIGS, dict(KEY, key="prices", content="1"))
        self.peer.get(CONFIGS, dict(KEY, key="prices"), token=people["mia"], status=403)
        self.assertEqual(self.peer.get(CONFIGS, dict(KEY, key="prices"), token=people["noah"])["content"], "1")
        self.peer.call("PUT", CONFIGS, dict(KEY, key="notes", content="own grant"), token=people["noah"])
        browser = CookieJar()
        self.assertEqual(self.peer.call("POST", SESSION, dict(username="mia", password=people["mia"]), cookies=browser)["role"], "writer")
        before = account("mia")

        with connect(self.peer, STREAM, KEY, people["mia"]) as kept, \
                connect(self.peer, STREAM, dict(KEY, key="prices"), people["noah"]) as closed:
            receive(kept, "config")
            receive(closed, "config")
            # 编辑角色降为只读，查看角色不再包含 prices。
            narrowed = self.primary.call("PUT", f"{ROLES}/orders-editor",
                                         dict(version=role["version"], grants=[dict(GRANT, access="read")]))
            self.primary.call("PUT", f"{ROLES}/prices-viewer",
                              dict(version=viewer["version"], grants=[dict(GRANT, name="elsewhere", access="read")]))
            self.primary.call("PUT", f"{ROLES}/orders-editor", dict(version=role["version"], grants=[GRANT]),
                              status=409, code="role_changed")
            self.peer.call("PUT", CONFIGS, dict(KEY, content="denied"), token=people["mia"], status=403)
            self.peer.get(CONFIGS, dict(KEY, key="prices"), token=people["noah"], status=403)
            self.peer.call("PUT", CONFIGS, dict(KEY, key="notes", content="still own"), token=people["noah"])
            self.primary.call("PUT", CONFIGS, dict(KEY, content="after"))
            self.assertNotEqual(receive(kept, "config")["revision"], 0)
            receive(closed, "denied")
        self.peer.get(OVERVIEW, cookies=browser, status=401)
        after = account("mia")
        self.assertNotEqual(before["version"], after["version"])
        self.assertTrue(after["hasCredential"])
        self.assertEqual((narrowed["description"], after["roleGrants"]), ("", [dict(GRANT, access="read")]))

        self.peer.call("DELETE", f"{ROLES}/orders-editor?version={narrowed['version']}", status=409, code="role_in_use")
        # 省略 roles 时保留角色，传空数组时解除。解除后只剩直接授权。
        edited = self.primary.call("PUT", f"{ACCOUNTS}/noah", dict(version=account("noah")["version"], enabled=True,
                                                                 grants=[dict(GRANT, name="notes")]))
        self.assertEqual(edited["roles"], ["orders-editor", "prices-viewer"])
        self.primary.call("PUT", f"{ACCOUNTS}/noah", dict(version=edited["version"], enabled=True, grants=[], roles=[]), status=400)
        freed = self.primary.call("PUT", f"{ACCOUNTS}/noah", dict(version=edited["version"], enabled=True,
                                                                grants=[dict(GRANT, name="notes")], roles=[]))
        self.assertEqual((freed["roles"], freed["roleGrants"]), ([], []))
        self.peer.get(CONFIGS, KEY, token=people["noah"], status=403)
        self.primary.call("PUT", f"{ACCOUNTS}/mia", dict(version=after["version"], enabled=True, roles=[],
                                                        grants=[dict(GRANT, access="read")]))
        self.peer.call("DELETE", f"{ROLES}/orders-editor?version={role['version']}", status=409, code="role_changed")
        self.peer.call("DELETE", f"{ROLES}/orders-editor?version={narrowed['version']}", status=204)
        self.primary.call("DELETE", f"{ROLES}/orders-editor?version={narrowed['version']}", status=404, code="role_not_found")
        actions = [e["action"] for e in self.primary.get(OVERVIEW)["events"] if e["target"] == "orders-editor"]
        self.assertEqual(sorted(actions), ["role.create", "role.delete", "role.update"])

    def test_role_edit_and_binding_race(self):
        """两个节点同时修改角色和绑定账号，账号得到的规则总是与角色最终内容一致。"""
        role = self.primary.call("POST", ROLES, dict(name="racing", grants=[GRANT]), status=201)
        with ThreadPoolExecutor(max_workers=8) as pool:
            for i in range(6):
                body = dict(username=f"racer-{i}", kind="service", roles=["racing"])
                grants = [dict(GRANT, name=f"target-{i}")]
                bind = pool.submit(self.peer.call, "POST", ACCOUNTS, body, status=201)
                edits = [pool.submit(node.call, "PUT", f"{ROLES}/racing", dict(version=role["version"], grants=grants), status=None)
                         for node in (self.primary, self.peer)]
                bind.result()
                self.assertEqual(sorted(e.result() for e in edits), [200, 409])
                role = next(r for r in self.primary.get(ROLES)["items"] if r["name"] == "racing")
                bound = [a for a in self.peer.get(ACCOUNTS)["items"] if "racing" in a["roles"]]
                self.assertEqual(len(bound), i + 1)
                self.assertTrue(all(a["roleGrants"] == grants for a in bound), bound)

    def test_concurrent_commands_have_one_winner(self):
        """两个节点并发创建和变更同一账号，仅一次操作成功。"""
        body = dict(username="deploy", kind="service", grants=[GRANT])
        with ThreadPoolExecutor(max_workers=2) as pool:
            calls = [pool.submit(node.call, "POST", ACCOUNTS, body, status=None)
                     for node in (self.primary, self.peer)]
            self.assertEqual(sorted(c.result() for c in calls), [201, 409])
            account = next(a for a in self.primary.get(ACCOUNTS)["items"] if a["username"] == "deploy")
            calls = [pool.submit(node.call, "POST", ACCOUNTS + "/deploy/rotate",
                                 dict(version=account["version"]), status=None)
                     for node in (self.primary, self.peer)]
            self.assertEqual(sorted(c.result() for c in calls), [200, 409])


if __name__ == "__main__":
    unittest.main(verbosity=2)
