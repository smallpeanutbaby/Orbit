"""两个独立 SQLite 目录与同一个加密快照通道，验证持续投递、应用和提升后的写入隔离。"""
import os
from pathlib import Path
import sqlite3
import subprocess
import tempfile
import unittest
from contextlib import closing

from cluster import DLL, Node, RUN, eventually
from orbit_http import CONFIGS
from releases import new_key


class ContinuousCopy(unittest.TestCase):
    def test_follow_and_promote(self):
        self.assertFalse(os.getenv("ORBIT_TEST_PROVIDER"), "请清除外部数据库测试参数")
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        root = Path(temp.name)
        leader = Node(str(root / "a"), "ship-" + RUN, "leader")
        receiver = Node(str(root / "b"), leader.cluster, "receiver")
        self.addCleanup(leader.stop)
        self.addCleanup(receiver.stop)
        options = dict(Orbit__Recovery__Path=str(root / "shared" / "latest.orbit"),
                       Orbit__Recovery__Key=new_key(), Orbit__ConfigKeys=new_key())
        env = {k: v for k, v in os.environ.items()
               if not k.lower().startswith(("orbit__", "dotnet_orbit__", "aspnetcore_", "kestrel__"))}
        env.update(options, Orbit__ClusterId=leader.cluster, Orbit__Mode="Cluster",
                   Orbit__DataDirectory=receiver.data, Orbit__Recovery__Action="follow",
                   Orbit__Recovery__IntervalSeconds="1", Orbit__UnhealthyAfterMs="1800",
                   Orbit__ExpireAfterMs="4500")
        command = [os.environ.get("DOTNET", "dotnet"), str(DLL)]
        # 首次启动时允许文件暂时缺失。主库稍后发布第一份快照。
        follower = subprocess.Popen(command, env=env, cwd=root, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)

        def stop_follow():
            if follower.poll() is None:
                follower.terminate()
                follower.wait(timeout=10)

        self.addCleanup(stop_follow)
        leader.start(**options, Orbit__Recovery__IntervalSeconds="1")

        def applied(revision):
            self.assertIsNone(follower.poll(), "常驻接收进程异常退出")
            database = root / "b" / "orbit.db"
            if not database.exists():
                return False
            with closing(sqlite3.connect(database)) as db:
                if not db.execute("SELECT 1 FROM sqlite_master WHERE name='orbit_versions'").fetchone():
                    return False
                return db.execute("SELECT revision FROM orbit_versions WHERE live=1").fetchone() == (revision,)

        key = {"key": "routing"}
        for content in ("east", "west"):
            change = leader.call("PUT", CONFIGS, dict(key, content=content))
            eventually(lambda: applied(change["revision"]), "备库没有应用最新修订", timeout=25)
        leader.stop()
        stop_follow()
        env.update(Orbit__Recovery__Action="promote")
        subprocess.run(command, env=env, cwd=root, check=True, timeout=30)
        receiver.start(**options)
        self.assertEqual(receiver.get(CONFIGS, key)["content"], "west")
        receiver.call("PUT", CONFIGS, dict(key, content="promoted"))
        # 旧接收进程重启后必须拒绝直接覆盖已接管写入的数据库。
        env.update(Orbit__Recovery__Action="follow")
        result = subprocess.run(command, env=env, cwd=root, capture_output=True, timeout=30)
        self.assertNotEqual(result.returncode, 0)
        self.assertEqual(receiver.get(CONFIGS, key)["content"], "promoted")


if __name__ == "__main__":
    unittest.main(verbosity=2)
