"""加密的本地快照。Orbit 完全不可用时，应用重启后仍能使用最后读到的内容。"""

import hashlib
import hmac
import json
import logging
import os
import secrets
import tempfile
import threading
import time
from typing import Callable, List, Optional, Tuple

from .models import OrbitError

log = logging.getLogger("orbithub_client")

# 内容没有变化时，每分钟最多更新一次快照的时间。
REFRESH = 60.0


class Snapshots:
    """每个查询保存为一个文件，文件名和内容都不能看出配置键、服务名和值。"""

    def __init__(self, folder: str, nodes: List[str], username: Optional[str], password: Optional[str]):
        try:
            from cryptography.hazmat.primitives.ciphers.aead import AESGCM
        except ImportError as error:
            raise RuntimeError("离线快照需要 cryptography，请安装 orbithub-client[snapshots]。") from error
        if not password:
            raise ValueError("离线快照用账号的密码加密，请提供账号和密码。")
        self._folder = os.path.abspath(folder)
        os.makedirs(self._folder, mode=0o700, exist_ok=True)
        self._key = hmac.new(password.encode(), b"orbit-snapshot", hashlib.sha256).digest()
        self._cipher = AESGCM(self._key)
        self._owner = [sorted(nodes), username]
        self._lock = threading.Lock()
        self._ticket = 0
        # 每个文件最后一次变更的序号、内容摘要和写入时间。
        self._written = {}

    def read(self, kind: str, query: dict, fetch: Callable[[], Tuple[dict, Optional[int]]]) -> Tuple[dict, Optional[int]]:
        """执行一次读取并保存结果。连不上 Orbit 时返回快照及其时间，无权访问或已不存在时删除快照。"""
        ticket = self.ticket()
        try:
            value, captured = fetch()
        except OrbitError as error:
            if error.status in (401, 403, 404):
                self.drop(kind, query)
            saved = self.load(kind, query) if error.status in (0, 429, 502, 503, 504) else None
            if saved is None:
                raise
            return saved
        # 服务端的副本可能比本地快照旧，不保存。
        if captured is None:
            self.save(kind, query, value, ticket)
        return value, captured

    def ticket(self) -> int:
        """在读取之前取得，用于避免较慢的旧结果覆盖后来的内容。"""
        with self._lock:
            self._ticket += 1
            return self._ticket

    def save(self, kind: str, query: dict, value: dict, ticket: int) -> None:
        name = self._name(kind, query)
        content = json.dumps(value, ensure_ascii=False, sort_keys=True).encode()
        digest = hashlib.sha256(content).digest()
        with self._lock:
            last, known, at = self._written.get(name, (0, None, 0.0))
            if last > ticket or (known == digest and time.monotonic() - at < REFRESH):
                return
            nonce = secrets.token_bytes(12)
            plain = b'{"capturedAt":%d,"value":%s}' % (int(time.time() * 1000), content)
            try:
                self._replace(name, nonce + self._cipher.encrypt(nonce, plain, name.encode()))
                self._written[name] = (ticket, digest, time.monotonic())
            except OSError as error:
                # 磁盘故障不影响已经成功的读取。
                log.warning("无法保存 Orbit 离线快照：%s", error)

    def load(self, kind: str, query: dict) -> Optional[Tuple[dict, int]]:
        """返回内容和取得内容的时间。文件不存在、已损坏或由其他账号写入时返回空。"""
        name = self._name(kind, query)
        try:
            with open(os.path.join(self._folder, name), "rb") as file:
                data = file.read()
            row = json.loads(self._cipher.decrypt(data[:12], data[12:], name.encode()))
            return row["value"], row["capturedAt"]
        except Exception as error:  # noqa: BLE001 解密失败的异常类型由 cryptography 定义
            if not isinstance(error, FileNotFoundError):
                log.warning("无法读取 Orbit 离线快照：%s", type(error).__name__)
            return None

    def drop(self, kind: str, query: dict) -> None:
        name = self._name(kind, query)
        with self._lock:
            self._ticket += 1
            self._written[name] = (self._ticket, None, 0.0)
            try:
                os.remove(os.path.join(self._folder, name))
            except FileNotFoundError:
                pass
            except OSError as error:
                log.warning("无法删除 Orbit 离线快照：%s", error)

    def _name(self, kind: str, query: dict) -> str:
        address = json.dumps([self._owner, kind, sorted((k, v) for k, v in query.items() if v is not None)], ensure_ascii=False)
        return hmac.new(self._key, address.encode(), hashlib.sha256).hexdigest() + ".orbit"

    def _replace(self, name: str, data: bytes) -> None:
        # 临时文件只有当前用户可以读写。写完后整体替换，进程中断不会留下半份快照。
        handle, temporary = tempfile.mkstemp(dir=self._folder)
        try:
            with os.fdopen(handle, "wb") as file:
                file.write(data)
            os.replace(temporary, os.path.join(self._folder, name))
        except BaseException:
            os.remove(temporary)
            raise
