"""用 .NET 10 SDK 与 Python 3.10+ 验证本地构建，不会继承应用数据库配置。"""
import os
from pathlib import Path
import subprocess
import sys

root = Path(__file__).resolve().parents[1]
dotnet = os.environ.get("DOTNET", "dotnet")
# 默认验证始终使用独立 SQLite。外部数据库复测须通过单独的 cluster.py 显式选择。
env = {k: v for k, v in os.environ.items()
       if not k.lower().startswith(("orbit__", "orbit_test_", "dotnet_orbit__", "aspnetcore_", "kestrel__"))}
env["ORBIT_TEST_BUILT"] = "1"
# 先验证依赖和编译，再运行单元测试与真实进程测试。任何一步失败都停止。
for cmd in [
    [dotnet, "restore", "Orbit.slnx", "--locked-mode", "-m:1"],
    [dotnet, "build", "Orbit.slnx", "--no-restore", "-c", "Release", "-m:1"],
    [dotnet, "test", "tests/Orbit.UnitTests", "--no-build", "-c", "Release", "-m:1"],
    [dotnet, "test", "tests/Orbit.GatewayTests", "--no-build", "-c", "Release", "-m:1"],
    *[[sys.executable, "-B", f"tests/{name}.py"] for name in
      ("architecture", "openapi_contract", "documentation", "packages", "integration", "migration", "startup", "authentication",
       "cluster", "identity", "security", "proxy", "releases", "services", "operations", "applications", "quota", "catalog", "streams", "connections", "resolver", "caching", "recovery", "replication", "failover", "sdk", "hosting", "gateways")],
]:
    print("+", *cmd, flush=True)
    subprocess.run(cmd, cwd=root, env=env, check=True)
