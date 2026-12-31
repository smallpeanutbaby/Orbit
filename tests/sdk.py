"""运行托管客户端，冻结服务端直到临时租约过期，然后验证重注册、续约和清理。"""
import os
import queue
import signal
import subprocess
import tempfile
import threading
import time
import unittest

from cluster import Node, WRITER, RUN, eventually
from failover import DEMO
from orbit_http import API, DISCOVERY, HEARTBEAT, INSTANCES


@unittest.skipIf(os.name == "nt", "此进程测试依赖 POSIX SIGSTOP 和 SIGCONT")
class ManagedClient(unittest.TestCase):
    def test_managed_client_reconnects_after_lease_expiry(self):
        """首地址属于另一个集群。目标集群离线时客户端也不能跨集群续约。"""
        with tempfile.TemporaryDirectory() as data:
            foreign = Node(data, "other-" + RUN, "other")
            target = Node(data, "managed-" + RUN, "target")
            # 客户端不知道这个节点。它持续续约，集群没有中断，实例的租约才会照常过期。
            witness = Node(data, target.cluster, "witness")
            try:
                foreign.start()
                target.start()
                witness.start()
                self.run_demo(foreign, target, witness)
            finally:
                witness.stop()
                target.stop()
                foreign.stop()

    def test_push_reconnects_to_surviving_peer(self):
        """真实 SDK 通过首个节点接收推送。关闭该节点后，连接和续约都能移到存活节点。"""
        with tempfile.TemporaryDirectory() as data:
            first = Node(data, "push-" + RUN, "first")
            peer = Node(data, first.cluster, "peer")
            try:
                first.start()
                peer.start()
                env = dict(os.environ, ORBIT_URL=f"{first.base},{peer.base}",
                           ORBIT_CLUSTER_ID=first.cluster, ORBIT_USERNAME="writer", ORBIT_PASSWORD=WRITER)
                with subprocess.Popen([os.environ.get("DOTNET", "dotnet"), str(DEMO), "--managed"],
                                      env=env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                                      encoding="utf-8") as demo:
                    lines = queue.Queue()

                    def receive():
                        for line in demo.stdout:
                            lines.put(line.strip())

                    threading.Thread(target=receive, daemon=True).start()
                    try:
                        namespace = lines.get(timeout=12).split()[-1]
                        self.assertIn("已托管", lines.get(timeout=12))
                        self.assertIn("在线列表 1", lines.get(timeout=12))

                        def nodes():
                            result = peer.get(API + "/subscriptions",
                                              dict(namespaceId=namespace, appId="demo-orders"))
                            return {row["nodeId"] for row in result["items"] if row["protocol"] == "sse"}

                        self.assertEqual(nodes(), {first.name})
                        first.stop()
                        eventually(lambda: peer.name in nodes(), "SDK 未重连到另一节点", timeout=15)
                        self.assertIn("连接中断", lines.get(timeout=8))
                        self.assertIn("在线列表 1", lines.get(timeout=8))
                        demo.send_signal(signal.SIGINT)
                        self.assertEqual(demo.wait(timeout=10), 0)
                        eventually(lambda: peer.name not in nodes(), "停止后仍有活动订阅")
                    finally:
                        if demo.poll() is None:
                            demo.kill()
            finally:
                first.stop()
                peer.stop()

    def test_adjusting_a_lease_and_replacing_its_owner(self):
        """运维调权、停用与替换元数据均保留活跃租约。跨节点重新注册后，旧持有者必须停止。"""
        with tempfile.TemporaryDirectory() as data:
            first = Node(data, "lease-" + RUN, "first")
            peer = Node(data, first.cluster, "peer")
            try:
                first.start()
                peer.start()
                self.exercise_ownership(first, peer)
            finally:
                first.stop()
                peer.stop()

    def exercise_ownership(self, first, peer):
        env = dict(os.environ, ORBIT_URL=first.base, ORBIT_CLUSTER_ID=first.cluster, ORBIT_USERNAME="writer", ORBIT_PASSWORD=WRITER)
        with subprocess.Popen([os.environ.get("DOTNET", "dotnet"), str(DEMO), "--managed"],
                              env=env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, encoding="utf-8") as demo:
            lines = queue.Queue()

            def receive():
                for line in demo.stdout:
                    lines.put(line.strip())

            threading.Thread(target=receive, daemon=True).start()
            try:
                ns = lines.get(timeout=12).split()[-1]
                self.assertIn("已托管", lines.get(timeout=12))
                self.assertIn("在线列表 1", lines.get(timeout=12))
                initial = peer.get(DISCOVERY, dict(namespaceId=ns, service="demo-orders"))["items"][0]
                key = {k: initial[k] for k in ("namespaceId", "group", "service", "zone", "ip", "port")}
                owner = initial["metadata"]["orbit.registration"]
                current = initial
                # 覆盖省略元数据、控制台回传完整字典、仅写业务字段三个输入。
                for values in (dict(weight=17), dict(enabled=False, metadata=initial["metadata"]),
                               dict(metadata={"release": "blue"})):
                    edit = dict(key, expectedState=current["stateTag"], **values)
                    edited = peer.call("PATCH", INSTANCES, edit)
                    self.assertEqual(edited["metadata"]["orbit.registration"], owner)
                    peer.call("POST", HEARTBEAT, dict(key, expectedState=current["stateTag"]), status=409)
                    eventually(lambda: peer.get(INSTANCES, key)["lastBeat"] > edited["lastBeat"], "运维编辑后续约中断")
                    current = peer.get(INSTANCES, key)
                    self.assertEqual(current["stateTag"], edited["stateTag"])
                    self.assertEqual(current["weight"], 17)
                self.assertFalse(current["enabled"])
                self.assertEqual(current["metadata"]["release"], "blue")
                # 暂停生产进程，防止它在删除和重新注册之间因 404 发起合法的自动重建。
                demo.send_signal(signal.SIGSTOP)
                try:
                    os.waitpid(demo.pid, os.WUNTRACED)
                    peer.call("DELETE", INSTANCES, dict(key, expectedState=current["stateTag"]), status=204)
                    replacement = peer.call("POST", INSTANCES,
                                            dict(key, weight=17, enabled=False, metadata=current["metadata"]), status=201)
                    self.assertNotEqual(replacement["metadata"]["orbit.registration"], owner)
                finally:
                    demo.send_signal(signal.SIGCONT)
                self.assertEqual(demo.wait(timeout=10), 1)
                # 调用方退出清理也不得触碰接管后的租约。
                self.assertEqual(peer.get(INSTANCES, key)["lastBeat"], replacement["lastBeat"])
            finally:
                if demo.poll() is None:
                    demo.kill()

    def run_demo(self, foreign, target, witness):
        env = dict(os.environ, ORBIT_URL=f"{foreign.base},{target.base}",
                   ORBIT_CLUSTER_ID=target.cluster, ORBIT_USERNAME="writer", ORBIT_PASSWORD=WRITER)
        with subprocess.Popen([os.environ.get("DOTNET", "dotnet"), str(DEMO), "--managed"],
                              env=env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                              encoding="utf-8") as demo:
            lines = queue.Queue()

            def receive():
                for line in demo.stdout:
                    lines.put(line.strip())

            threading.Thread(target=receive, daemon=True).start()
            try:
                ns = lines.get(timeout=10).split()[-1]
                self.assertTrue(ns.startswith("demo-"))
                self.assertIn("已托管", lines.get(timeout=10))
                self.assertIn("在线列表 1", lines.get(timeout=10))
                query = dict(namespaceId=ns, service="demo-orders")

                def discover():
                    return target.get(DISCOVERY, query)["items"]

                first = discover()[0]
                self.assertIn("orbit.registration", first["metadata"])
                # 暂停超过测试集群 4.5 秒的过期阈值，同时保留相同的监听地址和数据库。
                target.proc.send_signal(signal.SIGSTOP)
                try:
                    time.sleep(6)
                    self.assertEqual(witness.get(DISCOVERY, query)["items"], [])
                    self.assertEqual(foreign.get(DISCOVERY, query)["items"], [])
                finally:
                    target.proc.send_signal(signal.SIGCONT)
                eventually(lambda: bool(discover()), "断线后没有重建租约", timeout=15)
                restored = discover()[0]
                self.assertGreater(restored["lastBeat"], first["lastBeat"])
                # 重建必须分配新代次。除保留字段外，业务元数据沿用原始注册设置。
                before, after = dict(first["metadata"]), dict(restored["metadata"])
                self.assertNotEqual(before.pop("orbit.registration"), after.pop("orbit.registration"))
                self.assertEqual(before, after)
                eventually(lambda: any(row["lastBeat"] > restored["lastBeat"] for row in discover()),
                           "重建后未继续续约")
                demo.send_signal(signal.SIGINT)
                self.assertEqual(demo.wait(timeout=10), 0)
                self.assertEqual(discover(), [])
                self.assertEqual(foreign.get(DISCOVERY, query)["items"], [])
            finally:
                if demo.poll() is None:
                    demo.kill()


if __name__ == "__main__":
    unittest.main(verbosity=2)
