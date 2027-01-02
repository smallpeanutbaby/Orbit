"""真实进程测试。先构建 Release，再运行 python3 tests/releases.py。"""

from base64 import b64encode
from concurrent.futures import ThreadPoolExecutor
from contextlib import closing
import json
import os
from pathlib import Path
import secrets
import sqlite3
import tempfile
import time
import unittest
from urllib.parse import urlencode
from urllib.request import build_opener, ProxyHandler, Request

from cluster import ADMIN, READER, RUN, WRITER, Node
from orbit_http import API, CONFIGS, HISTORY, NAMESPACES, WATCH


RELEASES = CONFIGS + "/releases"
RESTORE = CONFIGS + "/restore"
IMPORT = CONFIGS + "/import"
EXPORT = CONFIGS + "/export"
CATALOG = CONFIGS + "/list"


def new_key():
    return b64encode(secrets.token_bytes(32)).decode("ascii")


class ReleaseTests(unittest.TestCase):
    """独立数据库目录和逻辑集群。外部数据库可复用审批、批处理及分页用例。"""

    def setUp(self):
        data = tempfile.TemporaryDirectory()
        self.addCleanup(data.cleanup)
        self.directory = Path(data.name)
        self.cluster = "releases-" + secrets.token_hex(8)
        self.primary = Node(data.name, self.cluster, "primary")
        self.peer = Node(data.name, self.cluster, "peer")
        self.addCleanup(self.primary.stop)
        self.addCleanup(self.peer.stop)
        self.ns = dict(namespaceId="orders-" + RUN)
        self.key = dict(self.ns, group="team", key="color")

    def propose(self, value, baseline=0, percentage=100, token=WRITER, status=200, code=None, **options):
        body = dict(self.key, content=value, expectedRevision=baseline, percentage=percentage, **options)
        return self.primary.call("POST", RELEASES, body, token=token, status=status, code=code)

    def decide(self, row, action, node=None, token=ADMIN, status=200, **options):
        path = f"{RELEASES}/{row['id']}/{action}?namespaceId={self.ns['namespaceId']}"
        return (node or self.primary).call("POST", path, token=token, status=status, **options)

    def test_approval_across_nodes(self):
        """不允许直接写、自己审核、重复审核。监听与单键查询跨节点选择相同灰度版本。"""
        settings = dict(Orbit__RequireApproval="true", Orbit__ConfigKeys=new_key())
        self.primary.start(**settings)
        self.peer.start(**settings)
        self.primary.call("PUT", CONFIGS, dict(self.key, content="bad"), status=409, code="approval_required")
        self.primary.call("DELETE", CONFIGS, self.key, status=409, code="approval_required")
        self.peer.call("POST", RESTORE, dict(self.key, revision=1, expectedRevision=0), status=409, code="approval_required")
        self.peer.call("POST", IMPORT, dict(self.ns, items=[dict(self.key, content="bad")]), status=409, code="approval_required")

        mine = self.propose("draft", token=ADMIN)
        self.decide(mine, "approve", status=409, code="release_actor_not_allowed")
        self.decide(mine, "cancel")
        pending = self.propose("blue")
        self.primary.call("DELETE", NAMESPACES, self.ns, status=409, code="namespace_not_empty")
        self.peer.get(CONFIGS, self.key, status=404)
        self.decide(pending, "approve", token=WRITER, status=403, code="permission_denied")
        with ThreadPoolExecutor(max_workers=2) as pool:
            statuses = list(pool.map(lambda node: self.decide(pending, "approve", node=node, status=None),
                                     (self.primary, self.peer)))
        self.assertEqual(sorted(statuses), [200, 409])
        stable = self.peer.get(CONFIGS, self.key)
        self.assertEqual(stable["content"], "blue")
        revision = stable["revision"]
        pending = self.propose("green", revision, 50)
        other = self.propose("another", revision)
        self.assertEqual(self.decide(pending, "approve", self.peer)["status"], "canary")
        self.decide(other, "approve", status=409, code="config_canary_active")
        self.assertEqual(self.primary.get(CONFIGS, self.key), stable)
        clients = {}
        for number in range(60):
            name = f"client-{number}"
            query = dict(self.key, clientId=name)
            chosen = self.peer.get(CONFIGS, query, token=READER)
            self.assertEqual(self.primary.get(CONFIGS, query), chosen)
            clients[chosen["content"]] = (name, chosen["revision"])
            if len(clients) == 2:
                break
        self.assertEqual(set(clients), {"blue", "green"})
        client, cursor = clients["green"]

        def watch(previous):
            fields = dict(clientId=client, items=[dict(self.key, revision=previous)], timeoutMs=0)
            return self.primary.call("POST", WATCH, fields, token=READER)["changes"]

        self.assertEqual(watch(revision)[0]["revision"], cursor)
        self.assertFalse(watch(cursor))
        self.decide(pending, "cancel", token=WRITER)
        self.assertEqual(watch(cursor)[0]["revision"], revision)
        self.decide(pending, "promote", status=409, code="release_state_conflict")
        repeat = self.propose("green", revision, 50)
        self.decide(repeat, "approve")
        self.assertEqual(self.peer.get(CONFIGS, dict(self.key, clientId=client))["content"], "green")
        self.assertEqual(self.decide(repeat, "promote", self.peer)["status"], "published")
        published = self.primary.get(CONFIGS, self.key)
        self.assertEqual(published["content"], "green")
        self.decide(other, "approve", status=409, code="config_changed")
        self.decide(other, "reject")
        deletion = self.propose(None, published["revision"], delete=True)
        self.decide(deletion, "approve")
        self.peer.get(CONFIGS, self.key, status=404)

    def test_approver_accounts(self):
        """审批人用自己的账号处理授权范围内的申请，不能修改配置，也不能批准自己提交的申请。"""
        for node in (self.primary, self.peer):
            node.start(Orbit__RequireApproval="true")
        scope = dict(self.ns, group="team", resource="config", name="color")
        approve, write = dict(scope, access="approve"), dict(scope, access="write")
        reviewer = self.account("reviewer", approve)
        author = self.account("author", write)
        lead = self.account("lead", write, approve)
        outsider = self.account("outsider", dict(approve, name="size"), dict(write, access="read"))
        self.assertEqual(self.peer.get(API + "/overview", token=reviewer)["role"], "approver")
        self.assertEqual(self.peer.get(API + "/overview", token=lead)["role"], "writer")

        first = self.propose("blue", token=author)
        for token in (author, outsider):
            self.decide(first, "approve", token=token, status=403, code="permission_denied")
        self.decide(first, "cancel", token=reviewer, status=409, code="release_actor_not_allowed")
        self.propose("red", token=reviewer, status=403, code="permission_denied")
        self.assertEqual([row["id"] for row in self.peer.get(RELEASES, self.ns, token=reviewer)["items"]], [first["id"]])
        approved = self.decide(first, "approve", self.peer, token=reviewer)
        self.assertEqual((approved["status"], approved["reviewer"]), ("published", "reviewer"))
        stable = self.primary.get(CONFIGS, self.key, token=reviewer)
        self.assertEqual(stable["content"], "blue")
        self.primary.call("PUT", CONFIGS, dict(self.key, content="red"), token=reviewer, status=403, code="permission_denied")
        self.primary.call("DELETE", CONFIGS, self.key, token=reviewer, status=403, code="permission_denied")
        actors = {row["action"]: row["actor"] for row in self.primary.get(API + "/audit", self.ns)["items"]}
        self.assertEqual((actors["release.submit"], actors["release.approve"]), ("author", "reviewer"))

        # 审核过灰度的人可以撤销，即使没有写入权限。
        canary = self.propose("green", stable["revision"], 50, token=lead)
        self.decide(canary, "approve", token=lead, status=409, code="release_actor_not_allowed")
        self.assertEqual(self.decide(canary, "approve", token=reviewer)["status"], "canary")
        self.assertEqual(self.decide(canary, "cancel", self.peer, token=reviewer)["status"], "cancelled")
        # 管理员提交的申请也能由审批人批准。
        mine = self.propose("violet", stable["revision"], token=ADMIN)
        self.assertEqual(self.decide(mine, "approve", token=lead)["status"], "published")
        rejected = self.propose("grey", self.primary.get(CONFIGS, self.key)["revision"], token=author)
        self.assertEqual(self.decide(rejected, "reject", token=reviewer)["status"], "rejected")

        body = dict(username="invalid", kind="person")
        for grants in ([dict(approve, resource="service")], [approve, approve], [write, dict(write, access="read")]):
            self.primary.call("POST", API + "/accounts", dict(body, grants=grants), status=400)

    def account(self, name, *grants):
        body = dict(username=name, kind="person", grants=grants)
        return self.primary.call("POST", API + "/accounts", body, status=201)["token"]

    def test_targets_select_the_same_clients_everywhere(self):
        """按 IP 和标签灰度。单键读取、长轮询和 SSE 在两个节点上结果一致，加密轮换后仍可放量。"""
        keys = new_key()
        for node in (self.primary, self.peer):
            node.start(Orbit__ConfigKeys=keys)
        stable = self.primary.call("PUT", CONFIGS, dict(self.key, content="blue"))
        revision = stable["revision"]
        targets = dict(ips=["127.0.0.1/32"], labels=dict(region=["hz", "sh"], env=["test"]))
        for percentage, invalid in ((100, targets), (None, dict(ips=["10.0.0.1/24"])), (None, dict(labels=dict(env=[])))):
            self.propose_targets("green", revision, invalid, percentage, status=400)
        # 本机的来源地址都是 127.0.0.1，因此先用不会命中的网段检查标签。
        labelled = self.propose_targets("green", revision, dict(targets, ips=["10.0.3.0/24"]))
        self.assertEqual((labelled["percentage"], labelled["targets"]["ips"]), (0, ["10.0.3.0/24"]))
        self.decide(labelled, "approve")
        listed = self.peer.get(RELEASES, self.ns)["items"][0]
        self.assertEqual(listed["targets"], labelled["targets"])
        hit, miss = dict(labels="env=test,region=sh"), dict(labels="env=prod,region=sh", clientId="web-1")
        cursor = None
        for node in (self.primary, self.peer):
            chosen = node.get(CONFIGS, dict(self.key, **hit), token=READER)
            self.assertEqual(chosen["content"], "green")
            cursor = chosen["revision"]
            for other in (miss, {}):
                self.assertEqual(node.get(CONFIGS, dict(self.key, **other), token=READER), stable)
            for labels, seen in ((dict(env="test", region="sh"), cursor), (dict(env="prod", region="sh"), revision)):
                body = dict(items=[dict(self.key, revision=0)], timeoutMs=0, labels=labels)
                self.assertEqual(node.call("POST", WATCH, body, token=READER)["changes"][0]["revision"], seen)
            self.assertEqual(self.first_event(node, hit)["revision"], cursor)
            self.assertEqual(self.first_event(node, miss)["revision"], revision)
        self.primary.get(CONFIGS, dict(self.key, labels="env"), status=400)
        self.decide(labelled, "cancel", token=WRITER)
        self.assertEqual(self.peer.get(CONFIGS, dict(self.key, **hit)), stable)

        addressed = self.propose_targets("violet", revision, targets)
        self.decide(addressed, "approve")
        self.assertEqual(self.peer.get(CONFIGS, dict(self.key, clientId="web-1"))["content"], "violet")
        self.assertEqual(self.peer.get(CONFIGS, self.key), stable)
        self.primary.stop()
        self.peer.stop()
        if os.name == "nt":
            # Windows 上只能强制结束进程，更换密钥前须等节点记录超时。
            time.sleep(3.5)
        self.primary.start(Orbit__ConfigKeys=new_key() + "," + keys)
        self.assertEqual(self.decide(addressed, "promote")["status"], "published")
        self.assertEqual(self.primary.get(CONFIGS, self.key)["content"], "violet")

    def test_several_candidates_follow_priority(self):
        """同一配置同时灰度三个版本。两个节点上的读取、长轮询和 SSE 结果一致，放量其中一个后其余自动结束。"""
        keys = new_key()
        for node in (self.primary, self.peer):
            node.start(Orbit__ConfigKeys=keys)
        stable = self.primary.call("PUT", CONFIGS, dict(self.key, content="blue"))
        revision = stable["revision"]
        for invalid in (dict(percentage=20, priority=0), dict(percentage=20, priority=101), dict(percentage=100, priority=50)):
            self.propose("bad", revision, status=400, **invalid)

        broad = self.propose("green", revision, 60)
        self.assertEqual(broad["priority"], 50)
        narrow = self.propose("red", revision, 15, priority=70)
        tagged = self.propose("gold", revision, 0, priority=90, targets=dict(labels=dict(region=["hz"])))
        for row in (broad, narrow, tagged):
            self.assertEqual(self.decide(row, "approve", self.peer)["status"], "canary")
        listed = {row["id"]: row["priority"] for row in self.peer.get(RELEASES, self.ns)["items"]}
        self.assertEqual([listed[row["id"]] for row in (broad, narrow, tagged)], [50, 70, 90])
        # 不会有客户端命中的申请不能批准，直接修改仍被阻止。
        hidden = self.propose("grey", revision, 10, priority=10)
        self.decide(hidden, "approve", status=409, code="config_canary_active")
        full = self.propose("full", revision)
        self.decide(full, "approve", status=409, code="config_canary_active")
        self.primary.call("PUT", CONFIGS, dict(self.key, content="direct"), status=409, code="config_canary_active")

        expected = {"gold": tagged["id"], "red": narrow["id"], "green": broad["id"], "blue": None}
        seen = {}
        for number in range(200):
            reader = dict(clientId=f"client-{number}")
            chosen = self.peer.get(CONFIGS, dict(self.key, **reader), token=READER)
            self.assertEqual(chosen["revision"], revision if chosen["content"] == "blue" else 2 ** 52 + expected[chosen["content"]])
            seen.setdefault(chosen["content"], (reader, chosen["revision"]))
            if len(seen) == 3:
                break
        self.assertEqual(set(seen), {"blue", "green", "red"})
        # 带标签的客户端即使也在比例之内，仍读到优先级最高的版本。
        seen["gold"] = (dict(seen["red"][0], labels="region=hz"), 2 ** 52 + tagged["id"])
        for node in (self.primary, self.peer):
            for content, (reader, cursor) in seen.items():
                chosen = node.get(CONFIGS, dict(self.key, **reader), token=READER)
                self.assertEqual((chosen["content"], chosen["revision"]), (content, cursor))
                body = dict(clientId=reader["clientId"], items=[dict(self.key, revision=0)], timeoutMs=0)
                if "labels" in reader:
                    body["labels"] = dict(region="hz")
                self.assertEqual(node.call("POST", WATCH, body, token=READER)["changes"][0]["revision"], cursor)
                self.assertEqual(self.first_event(node, reader)["revision"], cursor)

        # 撤销优先级高的候选后，它的客户端落到下一个候选，其他客户端不受影响。
        self.decide(narrow, "cancel", token=WRITER)
        for content, now in (("red", "green"), ("green", "green"), ("blue", "blue"), ("gold", "gold")):
            self.assertEqual(self.peer.get(CONFIGS, dict(self.key, **seen[content][0]), token=READER)["content"], now)

        self.primary.stop()
        self.peer.stop()
        if os.name == "nt":
            time.sleep(3.5)
        self.primary.start(Orbit__ConfigKeys=new_key() + "," + keys)
        self.assertEqual(self.primary.get(CONFIGS, dict(self.key, **seen["gold"][0]))["content"], "gold")
        self.assertEqual(self.decide(tagged, "promote")["status"], "published")
        self.assertEqual({self.primary.get(CONFIGS, dict(self.key, **reader))["content"] for reader, _ in seen.values()}, {"gold"})
        states = {row["id"]: row["status"] for row in self.primary.get(RELEASES, self.ns)["items"]}
        self.assertEqual([states[row["id"]] for row in (broad, narrow, tagged)], ["cancelled", "cancelled", "published"])
        events = self.primary.get(API + "/audit", self.ns)["items"]
        self.assertIn((f"team/color#{broad['id']}", "admin"),
                      {(e["target"], e["actor"]) for e in events if e["action"] == "release.cancel"})
        self.primary.call("PUT", CONFIGS, dict(self.key, content="direct"))

    def propose_targets(self, value, baseline, targets, percentage=None, status=200):
        body = dict(self.key, content=value, expectedRevision=baseline, targets=targets)
        if percentage is not None:
            body["percentage"] = percentage
        return self.primary.call("POST", RELEASES, body, token=WRITER, status=status)

    def first_event(self, node, reader):
        """读取 SSE 的首个配置事件后断开。"""
        query = urlencode(dict(self.key, **reader))
        request = Request(node.base + CONFIGS + "/stream?" + query, headers={"Authorization": "Bearer " + READER})
        with build_opener(ProxyHandler({})).open(request, timeout=10) as stream:
            for line in stream:
                if line.startswith(b"data:") and b"revision" in line:
                    return json.loads(line[5:])
        self.fail("没有收到配置事件")

    def test_catalog_restore_and_import_transaction(self):
        """批量导入中途出错时整批回滚，按组检索、删除找回、版本冲突与权限过滤均走真实 SQL。"""
        self.primary.start()
        fields = dict(group="team", key="color", content="green", expectedRevision=0)
        broken = dict(group="team", key="prices", format="json", content="{")
        self.primary.call("POST", IMPORT, dict(self.ns, items=[fields, broken]), status=400, code="config_content_invalid")
        self.primary.get(CONFIGS, self.key, status=404)
        self.primary.call("POST", IMPORT, dict(self.ns, items=[fields, fields]), status=400, code="invalid_request")
        items = [fields, dict(broken, content="{}"), dict(fields, key="hidden")]
        self.assertEqual(self.primary.call("POST", IMPORT, dict(self.ns, items=items)), {"imported": 3})
        # 即使文件没有版本条件，批量导入也只能新建。
        self.primary.call("POST", IMPORT, dict(self.ns, items=[dict(self.key, content="ignored")]), status=409, code="config_changed")
        exported = self.primary.get(EXPORT, self.ns)
        self.assertEqual(len(exported["items"]), 3)
        self.primary.call("POST", IMPORT, exported, status=409)
        copy = dict(exported, namespaceId="copy-" + RUN)
        self.assertEqual(self.primary.call("POST", IMPORT, copy), {"imported": 3})

        grant = dict(self.ns, resource="config", group="team", name="color", access="write")
        account = dict(username="alicia", kind="person",
                       grants=[grant, dict(grant, name="prices", access="metadata")])
        token = self.primary.call("POST", API + "/accounts", account, status=201)["token"]
        page = self.primary.get(CATALOG, dict(self.ns, group="team", pageSize=1), token=token)
        self.assertEqual((page["total"], len(page["items"])), (2, 1))
        self.assertNotIn("content", page["items"][0])
        matched = self.primary.get(CATALOG, dict(self.ns, key="olo"), token=token)
        self.assertEqual(matched["items"][0]["key"], "color")
        self.assertEqual(self.primary.get(EXPORT, self.ns, token=token)["items"], [dict(fields, format="text")])
        self.primary.call("POST", IMPORT, exported, token=token, status=403)
        value = self.primary.get(CONFIGS, self.key)
        self.primary.call("DELETE", CONFIGS, self.key, status=204)
        removed = dict(self.ns, deleted="true")
        self.assertEqual(self.primary.get(CATALOG, removed)["total"], 1)
        restore = dict(self.key, revision=value["revision"], expectedRevision=0)
        new = self.primary.call("POST", RESTORE, restore, token=token)
        self.assertEqual(new["content"], value["content"])
        self.assertGreater(new["revision"], value["revision"])
        self.primary.call("POST", RESTORE, restore, status=409, code="config_changed")
        self.assertFalse(self.primary.get(CATALOG, removed)["items"])

    @unittest.skipIf(os.environ.get("ORBIT_TEST_PROVIDER"), "需读取测试专用 SQLite 文件")
    def test_existing_rows_rotation_and_history(self):
        """先写明文，再启用密钥，轮换后移除旧密钥。检查数据库本身及客户端读回。"""
        self.primary.start()
        rows = [dict(group="team", key=f"extra-{i}", content="sensitive") for i in range(35)]
        self.primary.call("POST", IMPORT, dict(self.ns, items=rows))
        old = self.primary.call("PUT", CONFIGS, dict(self.key, content="sensitive-original"))
        latest = self.primary.call("PUT", CONFIGS, dict(self.key, content="sensitive-current"))
        proposal = self.propose("sensitive-candidate", latest["revision"])
        self.primary.stop()
        first, second = new_key(), new_key()
        prefixes = []
        for ring in (first, second + "," + first, second):
            self.primary.start(Orbit__ConfigKeys=ring)
            history = self.primary.get(HISTORY, self.key)["items"]
            self.assertEqual(history, [latest, old])
            self.assertEqual(self.primary.get(RELEASES + "/" + str(proposal["id"]), self.ns), proposal)
            index = self.primary.get(RELEASES, self.ns)["items"]
            self.assertNotIn("content", index[0])
            self.primary.stop()
            with closing(sqlite3.connect(self.directory / "orbit.db")) as db:
                encrypted = db.execute("SELECT digest,content FROM orbit_versions UNION ALL "
                                       "SELECT digest,content FROM orbit_releases").fetchall()
                self.assertEqual(len(encrypted), 38)
                self.assertTrue(all(tag.startswith("g1:") and "sensitive" not in value for tag, value in encrypted))
                self.assertEqual(len({tag for tag, _ in encrypted}), 1)
                prefixes.append(encrypted[0][0])
        self.assertNotEqual(prefixes[0], prefixes[1])
        self.assertEqual(prefixes[1], prefixes[2])
        # 密钥没有变化时启动不再检查全部正文。上次启动没有登记完成，则必须重新检查，不能留下明文。
        with closing(sqlite3.connect(self.directory / "orbit.db")) as db:
            db.execute("UPDATE orbit_versions SET content='sensitive',digest='' WHERE data_id='extra-34'")
            db.execute("UPDATE orbit_profiles SET release_policy='direct/'")
            db.commit()
        self.primary.start(Orbit__ConfigKeys=second)
        self.assertEqual(self.primary.get(CONFIGS, dict(self.ns, group="team", key="extra-34"))["content"], "sensitive")
        self.primary.stop()
        with closing(sqlite3.connect(self.directory / "orbit.db")) as db:
            self.assertEqual(db.execute("SELECT DISTINCT digest FROM orbit_versions").fetchall(), [(prefixes[2],)])
        self.primary.start(Orbit__ConfigKeys=second)
        self.decide(proposal, "approve")
        self.assertEqual(self.primary.get(CONFIGS, self.key)["content"], "sensitive-candidate")
        with closing(sqlite3.connect(self.directory / "orbit.db")) as db:
            raw = db.execute("SELECT content FROM orbit_versions WHERE data_id='color' AND live=1").fetchone()[0]
            modified = ("A" if raw[0] != "A" else "B") + raw[1:]
            db.execute("UPDATE orbit_versions SET content=? WHERE data_id='color' AND live=1", (modified,))
            db.commit()
        self.primary.get(CONFIGS, self.key, status=500)
        # 同时到达的请求会合并读取和写入。只有访问损坏配置的请求失败，其他请求照常完成。
        others = [dict(self.ns, group="team", key=f"extra-{i}") for i in range(20)]

        def use(index):
            if index % 5 == 0:
                self.primary.get(CONFIGS, self.key, status=500)
                self.primary.call("PUT", CONFIGS, dict(self.key, content="overwrite"), status=500)
            else:
                self.assertEqual(self.primary.get(CONFIGS, others[index % 20])["content"], "sensitive")
                saved = self.primary.call("PUT", CONFIGS, dict(self.ns, key=f"beside-{index}", content="new"))
                self.assertEqual(saved["content"], "new")

        with ThreadPoolExecutor(20) as pool:
            list(pool.map(use, range(100)))


if __name__ == "__main__":
    unittest.main(verbosity=2)
