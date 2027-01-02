"""在临时目录启动三台独立 etcd，实测领导者故障、丢失多数派和主库写入权交接。

设置 ORBIT_TEST_PROVIDER 和 ORBIT_TEST_CONNECTION_STRING 后，只运行共用数据库的用例。
"""

from concurrent.futures import ThreadPoolExecutor
import os
from pathlib import Path
import shutil
import socket
import subprocess
import tempfile
import time
import unittest
from urllib.request import Request, build_opener, ProxyHandler
from urllib.error import URLError

from cluster import Node, RUN, READER, eventually
from orbit_http import API, CONFIGS, INSTANCES
import recovery
from releases import new_key


STATUS = API + "/consensus"


def ports(count):
    sockets = []
    try:
        for _ in range(count):
            connection = socket.socket()
            connection.bind(("127.0.0.1", 0))
            sockets.append(connection)
        return [f"http://127.0.0.1:{s.getsockname()[1]}" for s in sockets]
    finally:
        for s in sockets:
            s.close()


class Voters:
    """每个成员使用独立目录，重启时沿用原数据和 ID。完全不访问现有 etcd。"""

    def __init__(self, root):
        self.root = root
        addresses = ports(6)
        self.clients, self.peers = addresses[:3], addresses[3:]
        self.processes = {}
        self.ids = {}

    def start(self, i):
        members = ",".join(f"node{n}={url}" for n, url in enumerate(self.peers))
        args = [os.getenv("ORBIT_ETCD", "etcd"), "--name", f"node{i}", "--data-dir", str(self.root / f"node{i}"),
                "--listen-client-urls", self.clients[i], "--advertise-client-urls", self.clients[i],
                "--listen-peer-urls", self.peers[i], "--initial-advertise-peer-urls", self.peers[i],
                "--initial-cluster", members, "--initial-cluster-token", "orbit-" + RUN]
        with (self.root / f"etcd-{i}.log").open("ab") as log:
            self.processes[i] = subprocess.Popen(args, stdout=log, stderr=log, cwd=self.root,
                env={k: v for k, v in os.environ.items() if not k.startswith("ETCD_")})

    def ready(self):
        import json
        for i, process in self.processes.items():
            if process.poll() is not None:
                raise RuntimeError((self.root / f"etcd-{i}.log").read_text()[-900:])
            try:
                query = Request(self.clients[i] + "/v3/maintenance/status", data=b"{}",
                                headers={"Content-Type": "application/json"})
                with build_opener(ProxyHandler({})).open(query, timeout=1) as reply:
                    info = json.load(reply)
                    if info.get("leader", "0") == "0":
                        return False
                    self.ids[info["header"]["member_id"]] = i
            except (URLError, OSError):
                return False
        return True

    def stop(self, i):
        process = self.processes.pop(i)
        if process.poll() is None:
            process.kill()
            process.wait(timeout=5)

    def close(self):
        for i in list(self.processes):
            self.stop(i)


@unittest.skipIf(os.getenv("ORBIT_TEST_PROVIDER"), "主备交接使用两个临时 SQLite 库")
class Consensus(unittest.TestCase):
    def setUp(self):
        root = tempfile.TemporaryDirectory()
        self.addCleanup(root.cleanup)
        self.root = Path(root.name)
        self.primary = Node(str(self.root / "primary"), "raft-" + RUN, "primary")
        self.standby = Node(str(self.root / "standby"), self.primary.cluster, "secondary")
        self.ship = self.root / "offsite" / "latest.orbit"
        self.voters = Voters(self.root)
        self.addCleanup(self.voters.close)
        self.addCleanup(self.primary.stop)
        self.addCleanup(self.standby.stop)
        self.settings = dict(Orbit__Recovery__Path=str(self.ship), Orbit__Recovery__Key=new_key(),
                             Orbit__Consensus__Endpoints=",".join(self.voters.clients))

    command = recovery.Recovery.command

    def test_election_quorum_and_handoff(self):
        for i in range(3):
            self.voters.start(i)
        eventually(self.voters.ready, "三成员 etcd 未就绪", 30)
        n = self.primary
        n.start(**self.settings)
        n.get(STATUS, token=READER, status=403)
        before = n.get(STATUS)
        self.assertTrue(before["enabled"] and before["writable"])
        self.assertEqual(before["quorum"], 2)
        self.assertEqual({m["nodeId"] for m in before["members"]}, set(self.voters.ids))
        key = dict(key="fenced")
        item = n.call("PUT", CONFIGS, dict(key, content="第一版"))

        # 等锁的写入不能占满线程，否则持锁的写入收到确认后无法提交。
        started = time.monotonic()
        with ThreadPoolExecutor(32) as pool:
            list(pool.map(lambda i: n.call("PUT", CONFIGS, dict(key=f"burst-{i}", content="并发")), range(64)))
        self.assertLess(time.monotonic() - started, 5)
        leader = self.voters.ids[before["leaderId"]]
        self.voters.stop(leader)

        def reelected():
            state = n.get(STATUS)
            return (state["term"] > before["term"] and state["leaderId"] != before["leaderId"]
                    and state["writable"] and sum(m["online"] for m in state["members"]) == 2)

        eventually(reelected, "剩余成员没有选出新领导者", 30)
        value = n.call("PUT", CONFIGS, dict(key, content="第二版", expectedRevision=item["revision"]))
        self.assertGreater(n.get(STATUS)["confirmed"], before["confirmed"])
        self.voters.stop((leader + 1) % 3)
        # 节点续约同时在争用写锁。连续写入都应及时收到确认失败，不能因排队等锁而超时。
        for _ in range(8):
            started = time.monotonic()
            n.call("PUT", CONFIGS, dict(key, content="禁止提交"), status=503, code="write_not_confirmed")
            self.assertLess(time.monotonic() - started, 6)
        self.assertFalse(n.get(STATUS)["writable"])
        self.assertEqual(n.get(CONFIGS, key), value)
        self.voters.start(leader)
        eventually(lambda: n.get(STATUS)["writable"], "多数派恢复后仍不可写", 35)
        n.call("PUT", CONFIGS, dict(key, content="第三版", expectedRevision=value["revision"]))

        # 故障注入刻意保留原入口，验证已交接写入权的前任主库无法继续提交。
        self.command(n, "backup")
        self.command(self.standby, "restore")
        self.command(self.standby, "promote")
        self.standby.start(**self.settings)
        self.assertEqual(self.standby.get(CONFIGS, key)["content"], "第三版")
        self.standby.call("PUT", CONFIGS, dict(key, content="交接成功"))
        self.assertFalse(n.get(STATUS)["writable"])
        n.call("PUT", CONFIGS, dict(key, content="旧主"), status=503, code="write_not_confirmed")
        n.call("POST", INSTANCES, dict(service="old", ip="127.0.0.1", port=8800), status=503, code="write_not_confirmed")
        self.assertEqual(n.get(CONFIGS, key)["content"], "第三版")
        self.assertEqual(self.standby.get(CONFIGS, key)["content"], "交接成功")


class SharedDatabase(unittest.TestCase):
    """几个集群共用数据库，只有其中一个绑定了共识组。"""

    def test_entry_without_consensus(self):
        """没有配置共识的节点可以管理其他集群，但不能向绑定了共识组的集群提交任何写入。"""
        root = tempfile.TemporaryDirectory()
        self.addCleanup(root.cleanup)
        voters = Voters(Path(root.name))
        self.addCleanup(voters.close)
        bound, plain = (Node(root.name, f"{name}-{RUN}", name) for name in ("bound", "plain"))
        for i in range(3):
            voters.start(i)
        eventually(voters.ready, "三成员 etcd 未就绪", 30)
        for node, settings in ((bound, dict(Orbit__Consensus__Endpoints=",".join(voters.clients))), (plain, {})):
            self.addCleanup(node.stop)
            node.start(**settings)
        key, host = dict(key="shared"), dict(service="shared", ip="127.0.0.1", port=8800)
        saved = bound.call("PUT", CONFIGS, dict(key, content="第一版"))
        bound.call("POST", INSTANCES, dict(host, ephemeral=False, weight=3), status=201)
        other = dict(headers={"X-Orbit-Cluster": bound.cluster}, status=503, code="write_not_confirmed")
        plain.call("PUT", CONFIGS, dict(key, content="绕过"), **other)
        plain.call("PUT", CONFIGS, dict(key="new", content="绕过"), **other)
        plain.call("DELETE", CONFIGS, key, **other)
        plain.call("PATCH", INSTANCES, dict(host, weight=9), **other)
        plain.call("POST", INSTANCES, dict(host, port=8801), **other)
        plain.call("DELETE", INSTANCES, host, **other)
        self.assertEqual(bound.get(CONFIGS, key), saved)
        bound.get(CONFIGS, dict(key="new"), status=404)
        self.assertEqual(bound.get(INSTANCES, host)["weight"], 3)
        bound.get(INSTANCES, dict(host, port=8801), status=404)
        # 拒绝之后连接仍可使用，本集群的写入不受影响。
        for content in ("一", "二", "三"):
            plain.call("PUT", CONFIGS, dict(key, content=content))
        self.assertEqual(plain.get(CONFIGS, key)["content"], "三")
        bound.call("PUT", CONFIGS, dict(key, content="第二版", expectedRevision=saved["revision"]))


if __name__ == "__main__":
    if not shutil.which(os.getenv("ORBIT_ETCD", "etcd")):
        raise SystemExit("请安装 etcd 3.5+，或指定 ORBIT_ETCD 可执行文件。")
    unittest.main(verbosity=2)
