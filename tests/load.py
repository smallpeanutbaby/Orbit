"""独立回环压测。使用临时 SQLite 和本次启动的 Release 进程，不接受远端地址或连接字符串。"""
import argparse
from concurrent.futures import ThreadPoolExecutor
import json
import math
import os
import platform
import tempfile
import threading
import time
from unittest.mock import patch
from urllib.request import Request, ProxyHandler, build_opener

from cluster import ADMIN, DLL, Node
from orbit_http import API, CONFIGS, DISCOVERY, INSTANCES, WATCH


def require(ok, reason):
    """性能样本必须同时满足功能断言，不能把错误返回当成低延迟请求。"""
    if not ok:
        raise RuntimeError(reason)


def percentiles(values):
    """以毫秒为单位取最近秩，排序后第 ceil(n*p) 个样本，编号从 1 开始。"""
    samples = sorted(values)
    return dict(count=len(samples), **{
        f"p{q}_ms": round(samples[math.ceil(len(samples) * q / 100) - 1], 3) for q in (50, 95, 99)
    })


def scrape(node):
    """读取进程工作集与累计指标，仅连接当前测试节点，不继承 HTTP 代理。"""
    request = Request(node.base + "/metrics", headers={"Authorization": "Bearer " + ADMIN})
    with build_opener(ProxyHandler({})).open(request, timeout=10) as result:
        lines = result.read().decode().splitlines()
    return {key: float(value) for key, value in (line.split() for line in lines if line.startswith("orbit_"))}


def histogram(first, last, kind):
    """累计直方图的区间差值仅能给出分位数所在桶的上界，不能当作精确延迟。"""
    name = "orbit_" + kind + "_seconds"

    def delta(key):
        return last[key] - first[key]

    count = int(delta(name + "_count"))
    require(count > 0, f"没有收集到 {kind} 指标")
    bins = sorted((float(k.split('"')[1]), delta(k)) for k in first if k.startswith(name + "_bucket{"))
    result = dict(count=count, mean_ms=round(1000 * delta(name + "_sum") / count, 5))
    for q in (50, 95, 99):
        upper = next(bound for bound, value in bins if value >= math.ceil(count * q / 100))
        result[f"p{q}_upper_ms"] = None if math.isinf(upper) else round(1000 * upper, 3)
    return result


def exercise(node, args):
    """每轮固定数量的并行读取、顺序写入和长轮询。每条通知都需要匹配刚写入的版本。"""
    scope = {"service": "orders", "namespaceId": "load"}
    watched = {"key": "release", "namespaceId": "load"}
    for i in range(args.instances):
        host = dict(scope, ip="127.0.0.1", port=18000 + i, zone=f"zone-{i % 4}", ephemeral=False)
        node.call("POST", INSTANCES, host, status=201)
    version = node.call("PUT", CONFIGS, dict(watched, content="initial", expectedRevision=0))["revision"]
    require(len(node.get(DISCOVERY, scope)["items"]) == args.instances, "预热时发现的实例数量不符")
    require(node.get(CONFIGS, watched)["revision"] == version, "预热配置读取失败")
    node.call("POST", WATCH, dict(items=[dict(watched, revision=version)], timeoutMs=0))
    identity = node.get(API + "/identity")
    require(node.get(API + "/overview")["provider"].lower() == "sqlite", "本工具仅允许 SQLite")

    times = {key: [] for key in ("discovery", "config_read", "config_write", "watch", "notify")}
    lock = threading.Lock()

    def measure(kind, method, url, body):
        start = time.perf_counter()
        value = node.call(method, url, body)
        end = time.perf_counter()
        with lock:
            times[kind].append((end - start) * 1000)
        return value, end

    def reader():
        for _ in range(10):
            hosts, _ = measure("discovery", "GET", DISCOVERY, scope)
            require(len(hosts["items"]) == args.instances, "服务发现丢失实例")
            config, _ = measure("config_read", "GET", CONFIGS, watched)
            require(config["revision"] > 0 and config["key"] == watched["key"], "配置读取错误")

    def writer(batch):
        for i in range(20):
            data = dict(watched, key="background", content=f"{batch}-{i}")
            config, _ = measure("config_write", "PUT", CONFIGS, data)
            require(config["content"] == data["content"], "写入响应与请求不一致")

    def watch(gate, revision):
        gate.wait(timeout=15)
        return measure("watch", "POST", WATCH, dict(items=[dict(watched, revision=revision)], timeoutMs=8000))

    first = scrape(node)
    memory = [first["orbit_memory_bytes"]]
    started = time.perf_counter()
    with ThreadPoolExecutor(max_workers=args.watchers + 3) as pool:
        for batch in range(args.rounds):
            gate = threading.Barrier(args.watchers + 1)
            waiting = [pool.submit(watch, gate, version) for _ in range(args.watchers)]
            gate.wait(timeout=15)
            tasks = [pool.submit(reader), pool.submit(reader), pool.submit(writer, batch)]
            # 不在创建线程后立即发布，给监听请求时间进入服务端等待阶段。
            time.sleep(0.5)
            memory.append(scrape(node)["orbit_memory_bytes"])
            require(not any(f.done() for f in waiting), "发布前已有监听提前返回")
            begin_publish = time.perf_counter()
            latest, _ = measure("config_write", "PUT", CONFIGS,
                                dict(watched, content=str(batch), expectedRevision=version))
            version = latest["revision"]
            for future in waiting:
                event, received = future.result()
                updates = event["changes"]
                require(len(updates) == 1 and updates[0]["revision"] == version and
                        updates[0]["key"] == watched["key"] and not updates[0]["deleted"], "监听修订号错误")
                times["notify"].append((received - begin_publish) * 1000)
            for task in tasks:
                task.result()
            memory.append(scrape(node)["orbit_memory_bytes"])
    elapsed = time.perf_counter() - started
    last = scrape(node)
    require(last["orbit_server_errors_total"] == first["orbit_server_errors_total"], "测量期间出现服务端错误")
    require(last["orbit_watch_seconds_count"] - first["orbit_watch_seconds_count"] ==
            args.watchers * args.rounds, "服务端监听次数不符")
    return {
        "version": identity["version"], "platform": platform.system() + " " + platform.machine(),
        "python": platform.python_version(), "workload": vars(args), "seconds": round(elapsed, 3),
        "client": {key: percentiles(values) for key, values in times.items()},
        "working_set_mib": {"initial": round(memory[0] / 2**20, 2),
                            "sample_max": round(max(*memory, last["orbit_memory_bytes"]) / 2**20, 2),
                            "end": round(last["orbit_memory_bytes"] / 2**20, 2)},
        "server": {name: histogram(first, last, name) for name in ("connection", "database", "watch")},
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--instances", type=int, default=80)
    parser.add_argument("--watchers", type=int, default=20)
    parser.add_argument("--rounds", type=int, default=5)
    args = parser.parse_args()
    if not (1 <= args.instances <= 2000 and 1 <= args.watchers <= 100 and 1 <= args.rounds <= 100):
        parser.error("实例数 1–2000，长轮询数和轮数均为 1–100。")
    require(DLL.is_file(), "请先执行 dotnet build Orbit.slnx -c Release")
    # 清理所有外部连接和宿主配置来源，固定 SQLite 存储及本地临时目录。
    env = {key: value for key, value in os.environ.items()
           if not key.lower().startswith(("orbit__", "orbit_test_", "dotnet_orbit__", "aspnetcore_", "kestrel__"))}
    with tempfile.TemporaryDirectory() as data, patch.dict(os.environ, env, clear=True):
        node = Node(data, "load", "local")
        try:
            node.start(Orbit__Provider="SQLite", Orbit__ConnectionString="", Orbit__NodeTimeoutMs="30000")
            print(json.dumps(exercise(node, args), indent=2))
        finally:
            node.stop()


if __name__ == "__main__":
    main()
