"""构建 Release 后运行 python3 tests/migration.py，使用独立临时目录验证 SQLite 升级。"""

from contextlib import closing, contextmanager
import hashlib
import json
import os
from pathlib import Path
import socket
import sqlite3
import subprocess
import tempfile
import time
import unittest
from urllib.error import URLError
from urllib.request import build_opener, ProxyHandler

from orbit_http import CONFIGS, DISCOVERY, HISTORY, INSTANCES, admin_account, request


DLL = Path(__file__).resolve().parents[1] / "src/Orbit/bin/Release/net10.0/Orbit.dll"
LOCAL = build_opener(ProxyHandler({}))
NS, GROUP = "测试环境", "订单 + & %"
SERVICE = dict(namespaceId=NS, group=GROUP, service="查询服务")
KEY = dict(namespaceId=NS, group=GROUP, key="订单.yaml")
GONE = dict(KEY, key="已删除.yaml")
META = {"备注": "中文 + & = % / \"引号\"\n第二行"}
PAST, CURRENT, NEW = "值: 第一版\n", "值: '中文 + & = %'\n", "值: 升级后\n"
NOW = 1700000000000


def seed(db):
    # 最早开发版的 Storage.cs 使用 PascalCase JSON 和全库自增的修订号，删除时写 NULL。
    db.executescript("""
        PRAGMA journal_mode=WAL;
        CREATE TABLE instances (id TEXT PRIMARY KEY, payload TEXT NOT NULL);
        CREATE TABLE revisions (
            revision INTEGER PRIMARY KEY AUTOINCREMENT,
            ns TEXT NOT NULL, grp TEXT NOT NULL, data_id TEXT NOT NULL,
            kind TEXT NOT NULL, content TEXT, modified INTEGER NOT NULL, md5 TEXT NOT NULL
        );
        CREATE INDEX by_config ON revisions(ns,grp,data_id,revision DESC);
    """)
    host = dict(NamespaceId=NS, GroupName=GROUP, ServiceName=SERVICE["service"],
                ClusterName="华东", Ip="127.0.0.1", Port=9001, Weight=2.5, Enabled=True,
                Healthy=True, Ephemeral=False, Metadata=META, LastBeat=NOW)
    identity = [NS, GROUP, host["ServiceName"], host["ClusterName"], host["Ip"], str(host["Port"])]
    db.execute("INSERT INTO instances VALUES (?,?)", (json.dumps(identity), json.dumps(host)))
    for rev, key, content in [(5, KEY, PAST), (7, GONE, "旧值"), (11, KEY, CURRENT), (19, GONE, None)]:
        digest = "" if content is None else hashlib.md5(content.encode()).hexdigest()
        db.execute("INSERT INTO revisions VALUES (?,?,?,?,?,?,?,?)",
                   (rev, NS, GROUP, key["key"], "yaml", content, NOW + rev, digest))
    db.commit()


class MigrationTests(unittest.TestCase):
    def setUp(self):
        self.assertTrue(DLL.is_file(), "请先执行 dotnet build Orbit.slnx -c Release")
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.directory = Path(tmp.name)
        self.file = self.directory / "orbit.db"
        with closing(sqlite3.connect(self.file)) as db:
            seed(db)

    @contextmanager
    # 在临时目录中运行真实宿主，可分别断言成功启动与迁移中止。
    def server(self, expected_error=None):
        with socket.socket() as sock:
            sock.bind(("127.0.0.1", 0))
            self.base = f"http://127.0.0.1:{sock.getsockname()[1]}"
        # 清除调用者的数据库、认证和地址配置，失败时也只会接触临时目录。
        env = {k: v for k, v in os.environ.items()
               if not k.lower().startswith(("orbit__", "aspnetcore_", "kestrel__", "dotnet_orbit__"))}
        env.update(Orbit__Provider="SQLite", Orbit__Mode="Standalone",
                   Orbit__DataDirectory=str(self.directory), Orbit__KeyDirectory=str(self.directory / "keys"))
        with tempfile.TemporaryFile() as log:
            proc = subprocess.Popen([os.environ.get("DOTNET", "dotnet"), str(DLL), "--urls", self.base],
                                    cwd=self.directory, env=env, stdout=log, stderr=subprocess.STDOUT)
            try:
                if expected_error:
                    self.assertNotEqual(proc.wait(timeout=15), 0)
                    log.seek(0)
                    self.assertIn(expected_error, log.read().decode(errors="replace"))
                else:
                    deadline = time.monotonic() + 20
                    while proc.poll() is None and time.monotonic() < deadline:
                        try:
                            with LOCAL.open(self.base + "/health", timeout=1):
                                break
                        except (URLError, OSError):
                            time.sleep(0.05)
                    else:
                        log.seek(0)
                        self.fail(log.read().decode(errors="replace") or "服务未就绪")
                yield
            finally:
                if proc.poll() is None:
                    proc.terminate()
                    try:
                        proc.wait(timeout=5)
                    except subprocess.TimeoutExpired:
                        proc.kill()
                        proc.wait()

    def call(self, method, path, values, **options):
        return request(self.base, method, path, values, account=admin_account(self.directory), **options)

    def history(self, key):
        return self.call("GET", HISTORY, key)["items"]

    # 旧表保留原来的列名和实例 JSON，读取时校验当前公开接口的字段和类型。
    def test_upgrade_and_restart(self):
        expected = [(11, CURRENT), (5, PAST)]
        for first in (True, False):
            with self.server():
                hosts = self.call("GET", DISCOVERY, SERVICE)["items"]
                self.assertEqual(len(hosts), 1)
                host = hosts[0]
                self.assertEqual({field: host[field] for field in SERVICE}, SERVICE)
                self.assertEqual(host["metadata"], META)
                self.assertFalse(host["ephemeral"])
                self.assertEqual((host["zone"], host["port"], host["lastBeat"]), ("华东", 9001, NOW))
                self.assertTrue(host["stateTag"])
                self.assertEqual(host["weight"], 2.5 if first else 3.5)
                snapshot = self.call("GET", CONFIGS, KEY)
                self.assertEqual({field: snapshot[field] for field in KEY}, KEY)
                self.assertEqual(snapshot["format"], "yaml")
                self.assertEqual((snapshot["revision"], snapshot["content"]), expected[0])
                self.call("GET", CONFIGS, GONE, status=404)
                self.assertEqual([(r["revision"], r["content"]) for r in self.history(GONE)], [(7, "旧值")])
                history = self.history(KEY)
                self.assertEqual(history[0], snapshot)
                self.assertEqual([(r["revision"], r["content"]) for r in history], expected)
                self.assertEqual(history[-1], dict(KEY, content=PAST, format="yaml",
                                                   modifiedAt=NOW + 5, revision=5))
                if first:
                    update = dict(SERVICE, ip="127.0.0.1", port=9001, zone="华东",
                                  weight=3.5, expectedState=host["stateTag"])
                    saved = self.call("PATCH", INSTANCES, update)
                    self.assertEqual(saved["weight"], 3.5)
                    self.assertNotEqual(saved["stateTag"], host["stateTag"])
                    edit = dict(KEY, content=NEW, format="yaml", expectedRevision=11)
                    latest = self.call("PUT", CONFIGS, edit)["revision"]
                    self.assertGreater(latest, 19)
                    self.assertEqual(self.history(KEY)[0]["revision"], latest)
                    expected.insert(0, (latest, NEW))
        with closing(sqlite3.connect(self.file)) as db:
            self.assertEqual(db.execute("SELECT revision FROM orbit_versions ORDER BY revision").fetchall(),
                             [(5,), (7,), (11,), (19,), (latest,)])
            self.assertEqual(db.execute("SELECT content,live FROM orbit_versions WHERE revision=19").fetchone(),
                             (None, 0))

    def test_multi_batch_tombstone_and_schema_guard(self):
        """同一键跨越多个批次，最新行删除时不得复活。较新库不能由旧程序误改。"""
        with closing(sqlite3.connect(self.file)) as db:
            db.executemany("INSERT INTO revisions VALUES (?,?,?,?,?,?,?,?)",
                [(i, NS, GROUP, "多批次", "text", str(i) if i < 100 else None, NOW + i, "")
                 for i in range(20, 101)])
            db.commit()
        with self.server():
            self.call("GET", CONFIGS, dict(KEY, key="多批次"), status=404)
        with closing(sqlite3.connect(self.file)) as db:
            stats = db.execute("SELECT COUNT(*),SUM(live) FROM orbit_versions WHERE data_id='多批次'").fetchone()
            self.assertEqual(stats, (81, 0))
            db.execute("INSERT INTO orbit_schema (step_id) VALUES (999)")
            db.commit()
        with self.server(expected_error="数据库版本高于当前服务"):
            pass

    def test_first_release_gains_canary_targets(self):
        """0.0.1 的库没有灰度指定客户端和优先级的列。升级后补上，升级前的申请仍可读取。"""
        releases = CONFIGS + "/releases"
        with self.server():
            self.call("PUT", CONFIGS, dict(KEY, content="v: 1", format="yaml"))
            current = self.call("GET", CONFIGS, KEY)
            body = dict(KEY, content="v: 2", format="yaml", expectedRevision=current["revision"], percentage=20)
            release = self.call("POST", releases, body)
            self.assertIsNone(release["targets"])
            self.assertEqual(release["priority"], 50)
        with closing(sqlite3.connect(self.file)) as db:
            db.execute("ALTER TABLE orbit_releases DROP COLUMN targets")
            db.execute("ALTER TABLE orbit_releases DROP COLUMN priority")
            db.execute("DELETE FROM orbit_schema WHERE step_id>=6")
            db.commit()
        with self.server():
            self.assertEqual(self.call("GET", releases + "/" + str(release["id"]), dict(namespaceId=NS)), release)
            targeted = self.call("POST", releases, dict(body, content="v: 3", percentage=0, targets=dict(ips=["10.0.1.8"]), priority=80))
            self.assertEqual((targeted["targets"], targeted["priority"]), (dict(ips=["10.0.1.8"], labels={}), 80))
        with closing(sqlite3.connect(self.file)) as db:
            self.assertEqual(db.execute("SELECT MAX(step_id) FROM orbit_schema").fetchone(), (7,))

    def test_required_column_type_aborts_startup(self):
        """存储类型漂移时停止，保留现场供管理员修复。"""
        with self.server():
            pass
        with closing(sqlite3.connect(self.file)) as db:
            db.execute("ALTER TABLE orbit_nodes RENAME COLUMN last_seen TO last_seen_backup")
            db.execute("ALTER TABLE orbit_nodes ADD COLUMN last_seen TEXT")
            db.commit()
        with self.server(expected_error="不兼容的列类型 orbit_nodes.last_seen"):
            pass

    # 模拟残缺旧表，确认失败后旧数据及原有结构仍可读取。
    def test_incomplete_schema_stops_without_partial_migration(self):
        with closing(sqlite3.connect(self.file)) as db:
            db.execute("DROP TABLE revisions")
            db.commit()
            before = db.execute("SELECT * FROM instances").fetchall()
        with self.server(expected_error="旧版数据库不完整"):
            with closing(sqlite3.connect(self.file)) as db:
                self.assertEqual(db.execute("SELECT * FROM instances").fetchall(), before)
                self.assertEqual(db.execute("SELECT name FROM sqlite_master WHERE name LIKE 'orbit_%'").fetchall(), [])


if __name__ == "__main__":
    unittest.main(verbosity=2)
