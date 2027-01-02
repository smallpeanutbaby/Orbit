"""托管一个临时实例：心跳、断线恢复、代表实例的连接和注销。"""

import logging
import random
import threading
import time
import uuid
from typing import Callable, Optional

from .models import Instance, OrbitError
from .transport import API, HEARTBEAT, Moved

INSTANCES = API + "/instances"
CONNECTION = INSTANCES + "/connection"
OWNER = "orbit.registration"
log = logging.getLogger("orbithub_client")


class Registration:
    """已注册的实例。用 with 或 close 保证退出时注销。error 不为空表示续约已经停止。"""

    def __init__(self, transport, address: dict, settings: dict, takeover: float,
                 on_error: Optional[Callable[[Exception], None]], linked: bool = False):
        self.error: Optional[Exception] = None
        self._transport, self._address, self._on_error = transport, address, on_error
        if OWNER in settings["metadata"]:
            raise ValueError(f"{OWNER} 是托管实例的保留字段。")
        # 服务端用保留键 orbit.registration 为每次注册分配代次，用来区分自己和之后占用同一地址的进程。
        metadata = dict(settings.pop("metadata"), **{OWNER: uuid.uuid4().hex})
        self._payload = dict(address, **settings, metadata=metadata, ephemeral=True)
        self._stop = threading.Event()
        self._wake = threading.Event()
        self._link = None
        self.instance = self._register(takeover)
        self._thread = threading.Thread(target=self._run, name="orbit-heartbeat", daemon=True)
        self._thread.start()
        if linked:
            self._link = _Link(transport, self)
            threading.Thread(target=self._link.run, name="orbit-connection", daemon=True).start()

    @property
    def connected(self) -> bool:
        """设置 remove_on_disconnect 后，代表实例的连接目前是否正常。没有连接时实例按租约过期。"""
        return self._link is not None and self._link.connected

    def __enter__(self):
        return self

    def __exit__(self, *_):
        self.close()

    def _register(self, takeover: float) -> Instance:
        deadline, failed = time.monotonic() + takeover, 1
        while True:
            try:
                return Instance.parse(self._transport.request("POST", INSTANCES, body=self._payload)[0])
            except OrbitError as error:
                # 单个节点可能断开了数据库，换一个节点再试。上次注册其实已经生效时会返回 409。
                if error.retryable:
                    self._transport.prefer_next()
                    if failed >= len(self._transport.nodes):
                        raise
                    failed += 1
                    continue
                # 上次进程崩溃时留下的租约到期后才能重新注册。持久实例不会过期，不必等待。
                if error.code != "instance_exists" or not self._wait_vacant(deadline):
                    raise

    def _wait_vacant(self, deadline: float) -> bool:
        while time.monotonic() < deadline:
            self._stop.wait(min(1.0, max(0.05, deadline - time.monotonic())))
            try:
                if not self._read().ephemeral:
                    return False
            except OrbitError as error:
                if error.status == 404:
                    return True
                if not error.retryable:
                    raise
                self._transport.prefer_next()
        return False

    def _read(self) -> Instance:
        return Instance.parse(self._transport.request("GET", INSTANCES, self._address)[0])

    def _run(self) -> None:
        # 租约较短时，恢复后也要赶在失联之前续约，因此重试间隔不超过正常的续约间隔。
        delay, retry, longest = 0.0, 0.25, 5.0
        while not self._stop.is_set():
            self._wake.wait(delay)
            self._wake.clear()
            if self._stop.is_set():
                return
            try:
                delay, retry = self._renew(), 0.25
                longest = min(5.0, max(1.0, delay))
            except Exception as error:  # noqa: BLE001 后台线程不能无声退出
                if not (isinstance(error, OrbitError) and error.retryable):
                    self.error = error
                    if self._on_error:
                        self._on_error(error)
                    else:
                        log.error("Orbit 实例续约已停止：%s", error)
                    if self._link:
                        self._link.restart()
                    return
                self._transport.prefer_next()
                delay = random.uniform(retry / 2, retry)
                retry = min(longest, retry * 2)

    def _renew(self) -> float:
        body = dict(self._address, expectedState=self.instance.state_tag)
        try:
            return self._transport.request("POST", HEARTBEAT, body=body)[0]["intervalMs"] / 1000
        except OrbitError as error:
            if error.status == 404:
                # 租约确实不存在时才重新注册。地址已被其他进程占用时返回 409，续约随之停止。
                try:
                    self.instance = Instance.parse(self._transport.request("POST", INSTANCES, body=self._payload)[0])
                except OrbitError as conflict:
                    if conflict.status != 409 or not self._still_owned():
                        raise
                    return 0.5
                if self._link:
                    self._link.restart()
                return 0.1
            if error.status == 409 and self._refresh():
                return 0.05
            raise

    def _still_owned(self) -> bool:
        """收到 404 之后又因地址已占用而不能注册，多半是回答 404 的节点登记落后。仍是自己的注册时继续续约。"""
        try:
            latest = self._read()
        except OrbitError as error:
            if error.status != 404:
                raise
            return True
        if latest.metadata.get(OWNER) != self.instance.metadata.get(OWNER):
            return False
        self.instance = latest
        return True

    def _refresh(self) -> bool:
        """设置被管理员修改后换用新的状态标记。代次不同说明地址已被其他进程占用。"""
        latest = self._read()
        if latest.metadata.get(OWNER) != self.instance.metadata.get(OWNER) or latest.state_tag == self.instance.state_tag:
            return False
        self.instance = latest
        return True

    def close(self) -> None:
        """停止续约并注销。实例已被其他进程占用时不会误删。注销失败时，实例在租约到期后自动移除。"""
        if self._stop.is_set():
            return
        self._stop.set()
        self._wake.set()
        self._thread.join()
        if self._link:
            self._link.restart()
        try:
            if not self._remove() and self._refresh():
                self._remove()
        except OrbitError as error:
            # 实例已经过期或被移除。
            if error.status != 404:
                raise

    def _remove(self) -> bool:
        """按最近的状态标记注销，设置刚被修改时返回 False。"""
        try:
            self._transport.request("DELETE", INSTANCES, dict(self._address, expectedState=self.instance.state_tag))
            return True
        except OrbitError as error:
            if error.status != 409:
                raise
            return False


class _Link:
    """保持一条代表实例的连接，让注册中心尽快发现进程退出。连接断开只是提示，续约是否继续仍由心跳决定。"""

    # 服务端默认在断开 2 秒后移除实例，首次重连必须在此之前完成。
    FIRST_DELAY, MAX_DELAY = 0.5, 10.0
    # 服务端版本较旧时不必频繁尝试，升级后会自动连上。
    UNSUPPORTED_DELAY = 30.0

    def __init__(self, transport, owner: Registration):
        self._transport, self._owner = transport, owner
        self._changed = threading.Event()
        self._lock = threading.Lock()
        self._opened = None
        self.connected = False

    def restart(self) -> None:
        """重新注册后代次已经改变，之前的连接不再有效，立即换用新的代次。停止托管时同样断开连接。"""
        with self._lock:
            self._changed.set()
            opened, self._opened = self._opened, None
        if opened:
            opened()

    def _enter(self, disconnect: Callable[[], None]) -> None:
        with self._lock:
            self._opened = disconnect
            outdated = self._changed.is_set()
        if outdated:
            disconnect()

    def run(self) -> None:
        owner, stop = self._owner, self._owner._stop
        delay, warned = self.FIRST_DELAY, False
        while not stop.is_set() and owner.error is None:
            self._changed.clear()
            generation = owner.instance.metadata.get(OWNER)
            within = None
            pause = 0.0
            try:
                for _ in self._transport.events(CONNECTION, dict(owner._address, registration=generation), self._enter):
                    if stop.is_set() or owner.error is not None:
                        return
                    self.connected, warned, delay = True, False, self.FIRST_DELAY
            except Moved as moved:
                within = moved.within
            except Exception as error:  # noqa: BLE001 权限错误和地址冲突由心跳报告
                if self._changed.is_set():
                    continue
                unsupported = isinstance(error, OrbitError) and error.status == 404 and error.code != "instance_not_found"
                if self.connected:
                    pause = random.uniform(0, self.FIRST_DELAY)
                else:
                    self._transport.prefer_next()
                    pause = self.UNSUPPORTED_DELAY if unsupported else random.uniform(0, delay)
                    delay = min(self.MAX_DELAY, delay * 2)
                    if unsupported and not warned:
                        warned = True
                        log.warning("服务端版本较旧，不支持连接断开后立即移除实例，进程崩溃后仍按租约过期。")
            finally:
                self.connected = False
            self._changed.wait(random.uniform(0, min(self.MAX_DELAY, within)) if within is not None else pause)
            # 连接一时建立不起来时，先续约一次表明进程仍在运行。
            if within is None and not self._changed.is_set():
                owner._wake.set()
