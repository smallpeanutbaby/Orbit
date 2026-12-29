"""独立 SQLite 导入演练。只写临时库，不读取外部测试数据库；Linux 可同时观测进程内存峰值。"""
from contextlib import closing
import json
import os
from pathlib import Path
import sqlite3
import subprocess
import tempfile
import time

from migration import DLL, NOW, seed


def run():
    # 每键 20 版，当前值与历史保留上限无关。批次边界不与键边界对齐。
    keys, versions = 1000, 20
    with tempfile.TemporaryDirectory() as folder:
        dbfile = Path(folder) / "orbit.db"
        with closing(sqlite3.connect(dbfile)) as db:
            seed(db)
            db.executemany("INSERT INTO revisions VALUES (?,?,?,?,?,?,?,?)",
                           ((i + 20, "load", "test", "item-" + str(i % keys), "text",
                             "A" * 1024, NOW + i, "") for i in range(keys * versions)))
            db.commit()
        env = {k: v for k, v in os.environ.items()
               if not k.lower().startswith(("orbit__", "dotnet_orbit__", "aspnetcore_", "kestrel__"))}
        env.update(Orbit__DataDirectory=folder, Orbit__KeyDirectory=str(Path(folder) / "keys"),
                   ASPNETCORE_URLS="http://127.0.0.1:0")
        start = time.monotonic()
        with tempfile.TemporaryFile() as log:
            proc = subprocess.Popen([os.getenv("DOTNET", "dotnet"), str(DLL)], cwd=folder,
                                    env=env, stdout=log, stderr=subprocess.STDOUT)
            try:
                # 动态端口由系统分配。以事务提交且默认节点入群作为完成条件。
                with closing(sqlite3.connect(dbfile, timeout=1)) as db:
                    while proc.poll() is None and time.monotonic() - start < 300:
                        if db.execute("SELECT 1 FROM sqlite_master WHERE name='orbit_nodes'").fetchone():
                            if db.execute("SELECT 1 FROM orbit_nodes WHERE last_seen>0").fetchone():
                                break
                        time.sleep(0.1)
                    else:
                        log.seek(0)
                        raise RuntimeError("迁移未在预算内完成 " + log.read().decode(errors="replace")[-1200:])
                    duration = time.monotonic() - start
                    memory = Path(f"/proc/{proc.pid}/status")
                    peak = next((int(s.split()[1]) for s in memory.read_text().splitlines()
                                 if s.startswith("VmHWM:")), None) if memory.is_file() else None
                    counts = db.execute("SELECT COUNT(*), SUM(live) FROM orbit_versions WHERE ns='load'").fetchone()
                    if counts != (keys * versions, keys):
                        raise AssertionError(f"迁移校验失败 {counts}")
                    print(json.dumps({"revisions": counts[0], "current": counts[1], "seconds": round(duration, 3),
                                      "peakRssKiB": peak, "sqliteBytes": sum(p.stat().st_size for p in
                                          Path(folder).glob("orbit.db*"))}))
            finally:
                if proc.poll() is None:
                    proc.terminate()
                    try:
                        proc.wait(timeout=10)
                    except subprocess.TimeoutExpired:
                        proc.kill()
                        proc.wait()


if __name__ == "__main__":
    run()
