"""用 .NET 10 SDK 与 Python 3.10+ 验证本地构建，不会继承应用数据库配置。"""
import os
from pathlib import Path
import subprocess
import sys

root = Path(__file__).resolve().parents[1]
dotnet = os.environ.get("DOTNET", "dotnet")
env = {k: v for k, v in os.environ.items() if not k.lower().startswith("orbit__")}
for cmd in [
    [dotnet, "restore", "Orbit.slnx", "--locked-mode", "-m:1"],
    [dotnet, "build", "Orbit.slnx", "--no-restore", "-c", "Release", "-m:1"],
    [dotnet, "test", "tests/Orbit.UnitTests", "--no-build", "-c", "Release", "-m:1"],
    *[[sys.executable, "-B", f"tests/{name}.py"] for name in
      ("architecture", "integration", "migration", "cluster", "failover")],
]:
    print("+", *cmd, flush=True)
    subprocess.run(cmd, cwd=root, env=env, check=True)
