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
from orbit_http import (
    API, CONFIGS, DISCOVERY, HEARTBEAT, HISTORY, INSTANCES, NAMESPACES,
    OVERVIEW, SERVICES, SESSION, WATCH,
)


ACCOUNTS = API + "/accounts"
TEAM = "team-" + RUN
SCOPE = dict(namespaceId=TEAM, group="shop")
KEY = dict(SCOPE, key="orders")
GRANT = dict(SCOPE, resource="config", name="orders", access="write")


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
