"""Linux/macOS 下以真实 C# 客户端验证主节点停止后的跨节点续约和发现。"""
from pathlib import Path
import os
import queue
import signal
import subprocess
import tempfile
import threading
import unittest

from cluster import Node, WRITER, eventually, RUN
from orbit_http import CONFIGS, DISCOVERY, OVERVIEW


DEMO = Path(__file__).resolve().parents[1] / "examples" / "DemoClient" / "bin" / "Release" / "net10.0" / "DemoClient.dll"


@unittest.skipIf(os.name == "nt", "本项进程测试需要 POSIX SIGINT")
class Failover(unittest.TestCase):
    def test_demo_keeps_new_revision_after_cold_start_on_second_node(self):
        """第一个地址在首次请求前已失效。确认示例在第二个节点注册，并保留其他人编辑的版本。"""
        data = tempfile.TemporaryDirectory()
        self.addCleanup(data.cleanup)
        a, b = (Node(data.name, "cold-" + RUN, name) for name in ["first", "second"])
        for node in (a, b):
            self.addCleanup(node.stop)
            node.start()
        a.stop()
        env = dict(os.environ, ORBIT_URL=f"{a.base},{b.base}", ORBIT_USERNAME="writer", ORBIT_PASSWORD=WRITER)
        with subprocess.Popen([os.environ.get("DOTNET", "dotnet"), str(DEMO), "--watch"],
                              env=env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                              encoding="utf-8") as demo:
            try:
                lines = queue.Queue()
                def consume():
                    for line in demo.stdout:
                        lines.put(line.strip())

                threading.Thread(target=consume, daemon=True).start()
                ns = lines.get(timeout=10).split()[-1]
                self.assertTrue(ns.startswith("demo-"))
                # 等待第一次成功心跳，确保示例已经保存了自己发布的版本号。
                for _ in range(6):
                    if "心跳成功" in lines.get(timeout=10):
                        break
                    self.assertIsNone(demo.poll())
                else:
                    self.fail("示例没有在第二个节点上完成首次续约")
                cfg = dict(namespaceId=ns, group="DEFAULT_GROUP", key="orders.json")
                original = b.get(CONFIGS, cfg)
                edited = b.call("PUT", CONFIGS, dict(cfg, format="json", content='{"pageSize":50}',
                                                     expectedRevision=original["revision"]))
                self.assertGreater(edited["revision"], original["revision"])
                demo.send_signal(signal.SIGINT)
                self.assertEqual(demo.wait(timeout=10), 0)
                self.assertEqual(b.get(CONFIGS, cfg), edited)
                self.assertEqual(edited["content"], '{"pageSize":50}')
                self.assertEqual(b.get(OVERVIEW, {"namespaceId": ns})["instances"], [])
            finally:
                if demo.poll() is None:
                    demo.kill()

    # 在首节点运行中断开后，观察两次实际续约和退出清理。
    def test_lease_survives_process_loss(self):
        data = tempfile.TemporaryDirectory()
        self.addCleanup(data.cleanup)
        a, b = (Node(data.name, "e2e-" + RUN, name) for name in ["first", "second"])
        for node in (a, b):
            self.addCleanup(node.stop)
            node.start()

        # 两个服务端进程与示例客户端共用同一网络，不依赖固定端口。
        env = dict(os.environ, ORBIT_URL=f"{a.base},{b.base}", ORBIT_USERNAME="writer", ORBIT_PASSWORD=WRITER)
        demo = subprocess.Popen([os.environ.get("DOTNET", "dotnet"), str(DEMO), "--watch"],
                                env=env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                                encoding="utf-8")

        def end():
            if demo.poll() is None:
                demo.kill()
            demo.wait(timeout=5)
            demo.stdout.close()

        self.addCleanup(end)
        output = queue.Queue()
        def consume():
            for line in demo.stdout:
                output.put(line.strip())

        threading.Thread(target=consume, daemon=True).start()
        ns = output.get(timeout=10).split()[-1]
        self.assertTrue(ns.startswith("demo-"))
        host = dict(namespaceId=ns, service="demo-orders")
        def last_beat():
            hosts = b.get(DISCOVERY, host)["items"]
            return hosts[0]["lastBeat"] if hosts else 0

        eventually(lambda: last_beat() > 0, "没有注册实例")
        cfg = dict(namespaceId=ns, group="DEFAULT_GROUP", key="orders.json")
        eventually(lambda: bool(b.get(OVERVIEW, {"namespaceId": ns})["configs"]), "配置未发布")
        a.stop(crash=True)
        first = last_beat()
        eventually(lambda: last_beat() > first, "主节点失败后，客户端未续约")
        # 不依靠旧心跳残余的租期判定成功。等待另一次来自备用节点的心跳。
        second = last_beat()
        eventually(lambda: last_beat() > second, "备用节点没有继续收到心跳")
        self.assertIsNone(demo.poll())
        self.assertIn("pageSize", b.get(CONFIGS, cfg)["content"])
        demo.send_signal(signal.SIGINT)
        self.assertEqual(demo.wait(timeout=10), 0)
        self.assertEqual(last_beat(), 0)
        b.call("GET", CONFIGS, cfg, status=404)


if __name__ == "__main__":
    unittest.main(verbosity=2)
