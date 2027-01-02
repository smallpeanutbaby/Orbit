"""本地应急文件。Orbit 不可用时，运维在文件中写入服务地址和配置并打开开关，应用不用重启就改用其中的内容。"""

import hashlib
import json
import logging
import os
import re
import threading
import time
from typing import Any, Callable, Dict, Iterable, Iterator, List, Optional, Set, Tuple

from .models import Config, Instance

log = logging.getLogger("orbithub_client")

INTERVAL = 1.0
MAX_SIZE = 16 * 1024 * 1024
# 修订号由内容计算，内容改变时随之改变。取值大于服务端分配的修订号。
FIRST_REVISION = 1 << 52


def _require(valid: bool, at: str, rule: str) -> None:
    if not valid:
        raise ValueError(f"本地应急文件的 {at} {rule}。")


def _text(item: dict, name: str, at: str, missing: Optional[str] = None) -> str:
    value = item.get(name)
    if value is None and missing is not None:
        return missing
    _require(isinstance(value, str) and bool(value.strip()), f"{at}.{name}", "必须是非空字符串")
    return value.strip()


def _items(parent: dict, name: str, prefix: str = "") -> Iterator[Tuple[dict, str]]:
    rows = parent.get(name)
    _require(rows is None or isinstance(rows, list), prefix + name, "必须是数组")
    for index, item in enumerate(rows or []):
        at = f"{prefix}{name}[{index}]"
        _require(isinstance(item, dict), at, "必须是对象")
        yield item, at


def _scope(item: dict, name: str, at: str) -> Tuple[str, str, str]:
    return _text(item, "namespaceId", at, "public"), _text(item, "group", at, "DEFAULT_GROUP"), _text(item, name, at)


def _number(value: Any) -> bool:
    return isinstance(value, (int, float)) and not isinstance(value, bool)


def _instance(item: dict, at: str, scope: Tuple[str, str, str]) -> Instance:
    ip, port, weight, metadata = _text(item, "ip", at), item.get("port"), item.get("weight"), item.get("metadata")
    _require(isinstance(port, int) and not isinstance(port, bool) and 0 < port <= 65535, at + ".port", "必须是 1 到 65535 的整数")
    weight = 1 if weight is None else weight
    _require(_number(weight) and 0 <= weight < float("inf"), at + ".weight", "必须是不小于零的数字")
    metadata = {} if metadata is None else metadata
    _require(isinstance(metadata, dict) and all(isinstance(value, str) for value in metadata.values()), at + ".metadata", "必须是值为字符串的对象")
    zone = _text(item, "zone", at, "DEFAULT")
    tag = hashlib.sha256(json.dumps([zone, ip, port, weight, sorted(metadata.items())]).encode()).hexdigest()
    return Instance(*scope, zone, ip, port, weight, True, True, False, metadata, "local-" + tag)


def _config(item: dict, at: str, scope: Tuple[str, str, str]) -> Config:
    content = item.get("content")
    _require(content is not None, at + ".content", "不能省略")
    # JSON 配置可以直接写成对象或数组，不必转义成字符串。
    nested = isinstance(content, (dict, list))
    _require(nested or isinstance(content, str), at + ".content", "必须是字符串、对象或数组")
    _require(nested or item.get("format") is not None, at + ".format", "不能省略，须与 Orbit 中的格式相同")
    kind = _text(item, "format", at, "json")
    _require(not nested or kind == "json", at + ".format", "在 content 为对象或数组时只能是 json")
    text = json.dumps(content, ensure_ascii=False) if nested else content
    revision = FIRST_REVISION + int.from_bytes(hashlib.sha256(f"{kind}\n{text}".encode()).digest()[:6], "big")
    return Config(*scope, kind, text, revision, 0, None, True)


class Content:
    """文件的内容。各语言的 SDK 使用相同的格式和默认值。"""

    def __init__(self, active: bool = False):
        self.active = active
        self.services: Dict[Tuple[str, str, str], List[Instance]] = {}
        self.configs: Dict[Tuple[str, str, str], Config] = {}

    @staticmethod
    def parse(data: bytes) -> "Content":
        try:
            root = json.loads(data.decode("utf-8-sig"))
        except ValueError as error:
            line = f"，第 {error.lineno} 行附近有误" if isinstance(error, json.JSONDecodeError) else ""
            raise ValueError(f"本地应急文件不是有效的 JSON{line}。") from None
        _require(isinstance(root, dict), "根节点", "必须是对象")
        active = root.get("enabled")
        _require(active is None or isinstance(active, bool), "enabled", "必须是 true 或 false")
        # 开关关闭时也检查全部内容，提前发现错误，不必等到故障时才知道文件不能使用。
        content = Content(bool(active))
        for item, at in _items(root, "services"):
            scope = _scope(item, "service", at)
            _require(item.get("instances") is not None, at + ".instances", "不能省略，没有可用的实例时写空数组")
            rows = [_instance(row, place, scope) for row, place in _items(item, "instances", at + ".")]
            _require(scope not in content.services, at, f"与前面的服务 {scope[2]} 重复")
            content.services[scope] = rows
        for item, at in _items(root, "configs"):
            scope = _scope(item, "key", at)
            config = _config(item, at, scope)
            _require(scope not in content.configs, at, f"与前面的配置 {scope[2]} 重复")
            content.configs[scope] = config
        return content if content.active else NONE

    def matching(self, table: dict, namespace: str, group: str, name: str) -> dict:
        """名称符合模式的内容，只有星号有特殊含义。没有星号时只匹配这一个名称。"""
        pattern = re.compile(".*".join(map(re.escape, name.split("*"))), re.DOTALL)
        return {key[2]: value for key, value in table.items() if key[:2] == (namespace, group) and pattern.fullmatch(key[2])}


NONE = Content()


def select(items: Iterable[Instance], zones: Optional[str], available_only: bool) -> List[Instance]:
    """与服务端查询使用相同的条件。"""
    allowed = zones.split(",") if zones else None
    return [item for item in items if (allowed is None or item.zone in allowed) and (item.weight > 0 or not available_only)]


class Overrides:
    """读取应急文件，最多每秒检查一次。文件不存在表示没有开启，之后出现时自动读取。"""

    def __init__(self, path: str):
        self.path = os.path.abspath(path)
        self._lock = threading.Lock()
        self._gates: List["Gate"] = []
        self._watching = False
        self._accepted = self._load()
        self._content = NONE if self._accepted is None else Content.parse(self._accepted)
        # 文件可能正在写入，连续两次读到相同的内容才认定它确实无效或已经删除。
        self._suspect: Optional[tuple] = None
        self._rejected: Optional[tuple] = None
        self._checked = time.monotonic()
        if self._content.active:
            self._report()

    @property
    def current(self) -> Content:
        if time.monotonic() - self._checked >= INTERVAL and self._lock.acquire(blocking=False):
            try:
                self._checked = time.monotonic()
                self._check()
            finally:
                self._lock.release()
        return self._content

    def _load(self) -> Optional[bytes]:
        try:
            with open(self.path, "rb") as file:
                data = file.read(MAX_SIZE + 1)
        except FileNotFoundError:
            return None
        _require(len(data) <= MAX_SIZE, "大小", "不能超过 16 MiB")
        return data

    def _check(self) -> None:
        data = content = error = None
        try:
            data = self._load()
            if data == self._accepted:
                self._suspect = self._rejected = None
                return
            content = NONE if data is None else Content.parse(data)
        except (OSError, ValueError) as problem:
            error = problem
        if data is None or error:
            settled = self._suspect == (data,)
            self._suspect = (data,)
            if not settled:
                return
        if error:
            # 同样的错误只报告一次。
            if self._rejected != (data,):
                self._rejected = (data,)
                log.error("本地应急文件 %s 无法使用，保持原来的状态。%s", self.path, error)
            return
        previous, self._content = self._content, content
        self._accepted, self._suspect, self._rejected = data, None, None
        if previous.active or content.active:
            self._report()

    def _report(self) -> None:
        if self._content.active:
            log.warning("正在使用本地应急文件 %s，包含 %d 个服务和 %d 个配置", self.path, len(self._content.services), len(self._content.configs))
        else:
            log.warning("本地应急文件已经关闭，恢复使用 Orbit 中的内容")

    def watch(self, gate: "Gate") -> None:
        """文件变化后通知各个订阅。没有订阅时不保留线程。"""
        with self._lock:
            self._gates.append(gate)
            if self._watching:
                return
            self._watching = True
        threading.Thread(target=self._run, name="orbit-override", daemon=True).start()

    def _run(self) -> None:
        while True:
            time.sleep(INTERVAL)
            content = self.current
            with self._lock:
                self._gates = [gate for gate in self._gates if not gate.closed]
                if not self._gates:
                    self._watching = False
                    return
                gates = list(self._gates)
            for gate in gates:
                gate.refresh(content)


class Gate:
    """
    一个订阅的出口。文件中有内容时通知文件中的内容，同时记住 Orbit 的最新内容，关闭开关后立即恢复。
    按模式订阅时各个名称互不影响。没有设置应急文件时直接通知。
    """

    def __init__(self, overrides: Optional[Overrides], find: Callable[[Content], dict], deliver: Callable[[str, Any], None],
                 closed: Callable[[], bool], gone: Any = None):
        self._overrides, self._find, self._deliver, self._closed, self._gone = overrides, find, deliver, closed, gone
        self._lock = threading.RLock()
        self._content = NONE
        self._local: Dict[str, Any] = {}
        self._live: Dict[str, Any] = {}
        # Orbit 中存在的名称，只用于按模式订阅，收到列表之前为空值。
        self._names: Optional[Set[str]] = None
        # 已经从文件中移除，还没有收到 Orbit 的内容，此前继续使用文件中的内容。
        self._waiting: Set[str] = set()

    @property
    def closed(self) -> bool:
        return self._closed()

    def start(self) -> None:
        if self._overrides:
            self.refresh(self._overrides.current)
            self._overrides.watch(self)

    def refresh(self, content: Content) -> None:
        with self._lock:
            if content is self._content:
                return
            self._content = content
            previous, self._local = self._local, self._find(content)
            self._waiting = (self._waiting | previous.keys()) - self._local.keys()
            for key, value in self._local.items():
                if key not in previous or previous[key] != value:
                    self._deliver(key, value)
            self._settle()

    def live(self, key: str, value: Any) -> None:
        """Orbit 中的内容有变化。"""
        if not self._overrides:
            self._deliver(key, value)
            return
        with self._lock:
            self._live[key] = value
            if self._names is not None:
                if value:
                    self._names.add(key)
                else:
                    self._names.discard(key)
                    del self._live[key]
            if key not in self._local:
                self._waiting.discard(key)
                self._deliver(key, value)

    def synced(self, names: Iterable[str]) -> None:
        """收到了 Orbit 中全部的名称。"""
        if self._overrides:
            with self._lock:
                self._names = set(names)
                self._settle()

    def _settle(self) -> None:
        for key in list(self._waiting):
            if key in self._live or self._names is not None and key not in self._names:
                self._waiting.discard(key)
                self._deliver(key, self._live.get(key, self._gone))
