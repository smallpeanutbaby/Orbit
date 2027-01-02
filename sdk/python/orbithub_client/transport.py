"""HTTP 请求、节点切换和事件流。"""

import base64
import http.client
import io
import json
import random
import socket
import time
from typing import Callable, Iterator, List, Optional, Tuple
from urllib.error import HTTPError, URLError
from urllib.parse import urlencode, urlsplit
from urllib.request import HTTPRedirectHandler, Request, build_opener
import zlib

from .models import OrbitError

API = "/api/v1"
HEARTBEAT = API + "/instances/heartbeat"
# 服务端每隔几秒发送一次 ping，超过这个时间没有任何数据说明连接已经失效。
STREAM_TIMEOUT = 18
# 节点可以用内存中 1 秒内核对过的内容响应这些读取。刚写入或收到通知后，其他节点可能还没有发现这次变更，
# 这段时间内要求当前内容，否则可能读到旧内容后不再收到通知。
RECENT = (API + "/configs", API + "/services/instances")
SETTLE = 2


class Moved(Exception):
    """节点请客户端改连其他节点，应在 within 秒内重新连接。"""

    def __init__(self, within: float):
        super().__init__("节点请客户端改连其他节点。")
        self.within = within


class _NoRedirect(HTTPRedirectHandler):
    """不跟随重定向，避免把密码带到其他地址。"""

    def redirect_request(self, *args, **kwargs):
        return None


class _Unpacked(io.RawIOBase):
    """边接收边解压。标准库的 GzipFile 会等缓冲区写满，不能及时交出事件。"""

    def __init__(self, response):
        self._response = response
        self._unpack = zlib.decompressobj(zlib.MAX_WBITS | 16)

    def readable(self) -> bool:
        return True

    def readinto(self, buffer) -> int:
        pending = self._unpack.unconsumed_tail
        while True:
            data = self._unpack.decompress(pending, len(buffer))
            if data:
                buffer[:len(data)] = data
                return len(data)
            pending = self._response.read1(65536)
            if not pending:
                return 0


class Transport:
    """按顺序尝试各节点，并记住最近成功的一个。"""

    def __init__(self, nodes: List[str], username: Optional[str], password: Optional[str], timeout: float):
        self.nodes = list(dict.fromkeys(node.rstrip("/") for node in nodes))
        for node in self.nodes:
            parts = urlsplit(node)
            if parts.scheme not in ("http", "https") or not parts.hostname or parts.path or parts.query or parts.username:
                raise ValueError(f"节点地址须为 HTTP(S) 根地址：{node}")
        if not self.nodes:
            raise ValueError("至少需要一个节点地址。")
        if bool(username) != bool(password):
            raise ValueError("账号和密码须同时提供。")
        self._headers = {}
        if username:
            self._headers["Authorization"] = "Basic " + base64.b64encode(f"{username}:{password}".encode()).decode()
        self._timeout = timeout
        self._preferred = 0
        self._changed = -float("inf")
        self._opener = build_opener(_NoRedirect)

    def prefer_next(self) -> None:
        self._preferred = (self._preferred + 1) % len(self.nodes)

    def _leave(self, used: int) -> None:
        """服务端请客户端离开 used 节点。随机选择另一个，避免全部集中到列表中的下一个。同一客户端的其他连接已经换过时跟随它。"""
        if len(self.nodes) > 1 and self._preferred == used:
            self._preferred = (used + random.randrange(1, len(self.nodes))) % len(self.nodes)

    def request(self, method: str, path: str, query: Optional[dict] = None, body: Optional[dict] = None) -> Tuple[dict, Optional[int]]:
        """返回响应正文和服务端副本的时间。"""
        def read(response):
            with response:
                data = response.read()
                captured = response.headers.get("X-Orbit-Captured-At")
                return json.loads(data) if data else {}, int(captured) if captured and captured.isdigit() else None

        try:
            return self._open(method, path, query, body, self._timeout, read)
        finally:
            # 结果不明的写入也可能已经生效。
            if method != "GET" and path != HEARTBEAT:
                self._changed = time.monotonic()

    def events(self, path: str, query: dict, opened: Optional[Callable[[Callable[[], None]], None]] = None) -> Iterator[Tuple[str, dict]]:
        """逐个返回事件，包括 ping。连接断开时抛出可以重试的错误。opened 收到可以从其他线程断开连接的函数。"""
        with self._open("GET", path, query, None, STREAM_TIMEOUT, lambda opened: opened, {"Accept-Encoding": "gzip"}) as response:
            packed = response.headers.get("Content-Encoding", "").lower() == "gzip"
            lines = io.BufferedReader(_Unpacked(response), 65536) if packed else response
            used, move = self._preferred, None
            if opened:
                opened(lambda: _disconnect(response))
            name, data = "", []
            while True:
                try:
                    line = lines.readline()
                except (OSError, http.client.HTTPException, zlib.error) as error:
                    raise OrbitError(0, None, f"订阅连接已断开：{error}") from error
                if not line:
                    raise OrbitError(0, None, "订阅连接已断开。")
                text = line.decode("utf-8").rstrip("\r\n")
                if text.startswith("event:"):
                    name = text[6:].strip()
                elif text.startswith("data:"):
                    data.append(text[5:].lstrip(" "))
                elif text.startswith("retry:") and text[6:].strip().isdigit():
                    move = int(text[6:]) / 1000
                elif not text and data:
                    if name == "denied":
                        raise OrbitError(403, "permission_denied", "订阅授权已失效。")
                    if name != "ping":
                        self._changed = time.monotonic()
                    yield name, _decode("\n".join(data))
                    name, data = "", []
                    if move is not None:
                        self._leave(used)
                        raise Moved(move)

    def _open(self, method, path, query, body, timeout, read, extra=None):
        suffix = "?" + urlencode({k: v for k, v in query.items() if v is not None}) if query else ""
        payload = None if body is None else json.dumps(body, ensure_ascii=False).encode("utf-8")
        headers = dict(self._headers, **({"Content-Type": "application/json"} if payload is not None else {}), **(extra or {}))
        if method == "GET" and path in RECENT and time.monotonic() - self._changed >= SETTLE:
            headers["Cache-Control"] = "max-age=1"
        # 只重发读取和续约。其他写入可能已经生效，由调用方核对后再决定。
        repeat = method == "GET" or path == HEARTBEAT
        start = self._preferred
        failure = None
        for attempt in range(len(self.nodes)):
            index = (start + attempt) % len(self.nodes)
            try:
                request = Request(self.nodes[index] + path + suffix, data=payload, headers=headers, method=method)
                result = read(self._opener.open(request, timeout=timeout))
                self._preferred = index
                return result
            except HTTPError as error:
                failure = _problem(error)
                # 被限流的请求没有执行，写入也可以换一个节点。
                if error.code != 429 and (not repeat or error.code not in (502, 503, 504)):
                    raise failure from None
            except (OSError, http.client.HTTPException, ValueError) as error:
                # 代理可能用 200 返回登录页，内容不是 JSON 时同样换一个节点。
                failure = OrbitError(0, None, f"节点 {self.nodes[index]} 没有返回有效响应：{getattr(error, 'reason', error)}")
                if not repeat and not _never_sent(error):
                    raise failure from error
        raise failure


def _disconnect(response) -> None:
    """断开正在被其他线程读取的连接。直接关闭响应会一直等到读取结束。"""
    try:
        response.fp.raw._sock.shutdown(socket.SHUT_RDWR)
    except (AttributeError, OSError):
        pass  # 连接已经断开。


def _decode(text: str) -> dict:
    try:
        return json.loads(text)
    except ValueError as error:
        raise OrbitError(0, None, "订阅收到了无法识别的内容。") from error


def _never_sent(error: Exception) -> bool:
    """连接都没有建立时，写入一定没有生效，可以换一个节点。"""
    reason = error.reason if isinstance(error, URLError) else error
    return isinstance(reason, (ConnectionRefusedError, socket.gaierror))


def _problem(error: HTTPError) -> OrbitError:
    code = detail = None
    try:
        with error:
            body = json.loads(error.read(65536))
        code, detail = body.get("code"), body.get("detail")
    except (ValueError, AttributeError, OSError, http.client.HTTPException):
        pass
    return OrbitError(error.code, code, detail or "请求未完成。")
