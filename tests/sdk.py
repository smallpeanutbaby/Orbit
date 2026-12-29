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
from orbit_http import DISCOVERY


@unittest.skipIf(os.name == "nt", "此进程测试依赖 POSIX SIGSTOP 和 SIGCONT")
class ManagedClient(unittest.TestCase):
    def test_managed_client_reconnects_after_lease_expiry(self):
        """首地址属于另一个集群。目标集群离线时客户端也不能跨集群续约。"""
        with tempfile.TemporaryDirectory() as data:
            foreign = Node(data, "other-" + RUN, "other")
            target = Node(data, "managed-" + RUN, "target")
            try:
                foreign.start()
                target.start()
                self.run_demo(foreign, target)
            finally:
                target.stop()
                foreign.stop()

    def run_demo(self, foreign, target):
        env = dict(os.environ, ORBIT_URL=f"{foreign.base},{target.base}",
                   ORBIT_CLUSTER_ID=target.cluster, ORBIT_TOKEN=WRITER)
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
                    self.assertEqual(foreign.get(DISCOVERY, query)["items"], [])
                finally:
                    target.proc.send_signal(signal.SIGCONT)
                eventually(lambda: bool(discover()), "断线后没有重建租约", timeout=15)
                restored = discover()[0]
                self.assertGreater(restored["lastBeat"], first["lastBeat"])
                self.assertEqual(first["metadata"], restored["metadata"])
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
