"""由 tests/sdks.py 启动。逐行读取 JSON 命令，把结果和通知逐行写到标准输出。"""

import json
from pathlib import Path
import sys
import threading

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from orbithub_client import OrbitClient, OrbitError  # noqa: E402

lock = threading.Lock()


def write(**fields):
    with lock:
        print(json.dumps(fields, ensure_ascii=False), flush=True)


def config(value):
    return value and dict(content=value.content, revision=value.revision, format=value.format, copied=value.captured_at is not None,
                          local=value.local)


def instances(items):
    return [dict(address=item.address, zone=item.zone, weight=item.weight, healthy=item.healthy) for item in items]


def failure(error):
    return dict(status=getattr(error, "status", -1), code=getattr(error, "code", None))


options = json.loads(sys.stdin.readline())
client = OrbitClient(options["nodes"], options.get("username"), options.get("password"), namespace=options["namespace"], group=options["group"],
                     client_id=options.get("clientId"), labels=options.get("labels"), timeout=2, snapshot_dir=options.get("snapshotDir"),
                     empty_protection=options.get("emptyProtection", False), override_file=options.get("overrideFile"))
handles = {}


def run(op, name, a):
    def report(error):
        write(event="error", name=name, **failure(error))

    if op == "get":
        return config(client.get_config(a["key"]))
    if op == "put":
        return config(client.put_config(a["key"], a["content"], format=a.get("format", "text"), expected_revision=a.get("expected")))
    if op == "delete":
        return client.delete_config(a["key"])
    if op == "discover":
        return instances(client.discover(a["service"], zones=a.get("zones")))
    if op == "pick":
        found = client.discover(a["service"])
        picks = [client.pick(found).address for _ in range(a["times"])]
        return {address: picks.count(address) for address in set(picks)}
    if op == "watch":
        handles[name] = client.watch_config(a["key"], lambda value: write(event="config", name=name, value=config(value)), on_error=report)
    elif op == "follow":
        handles[name] = client.watch_service(a["service"], lambda items: write(event="service", name=name, value=instances(items)),
                                             reconnect_grace=a.get("grace", 10), on_error=report)
    elif op == "watchAll":
        handles[name] = client.watch_configs(a["key"], lambda key, value: write(event="config", name=name, value=[key, config(value)]), on_error=report)
    elif op == "followAll":
        handles[name] = client.watch_services(a["service"], lambda service, items: write(event="service", name=name, value=[service, instances(items)]),
                                              reconnect_grace=a.get("grace", 10), on_error=report)
    elif op == "register":
        handles[name] = client.register(a["service"], a["ip"], a["port"], zone=a.get("zone", "DEFAULT"), weight=a.get("weight", 1),
                                        metadata=a.get("metadata"), takeover_timeout=a.get("takeover", 0), on_error=report,
                                        remove_on_disconnect=a.get("linked", False))
    elif op == "check":
        try:
            OrbitClient("http://127.0.0.1", override_file=a["path"])
        except ValueError as error:
            return str(error)
    elif op == "close":
        handles.pop(name).close()
    else:
        raise ValueError(op)


write(event="ready")
for line in sys.stdin:
    command = json.loads(line)
    try:
        write(id=command["id"], result=run(command["op"], command.get("name"), command))
    except OrbitError as error:
        write(id=command["id"], error=failure(error))
