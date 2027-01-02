"""托管一个临时实例：心跳、断线恢复和注销。"""

import logging
import random
import threading
import time
import uuid
from typing import Callable, Optional

from .models import Instance, OrbitError
from .transport import API, HEARTBEAT

INSTANCES = API + "/instances"
OWNER = "orbit.registration"
log = logging.getLogger("orbithub_client")


class Registration:
    """已注册的实例。用 with 或 close 保证退出时注销。error 不为空表示续约已经停止。"""

    def __init__(self, transport, address: dict, settings: dict, takeover: float,
                 on_error: Optional[Callable[[Exception], None]]):
        self.error: Optional[Exception] = None
        self._transport, self._address, self._on_error = transport, address, on_error
        if OWNER in settings["metadata"]:
            raise ValueError(f"{OWNER} 是托管实例的保留字段。")
        # 服务端用保留键 orbit.registration 为每次注册分配代次，用来区分自己和之后占用同一地址的进程。
        metadata = dict(settings.pop("metadata"), **{OWNER: uuid.uuid4().hex})
        self._payload = dict(address, **settings, metadata=metadata, ephemeral=True)
        self._stop = threading.Event()
        self.instance = self._register(takeover)
        self._thread = threading.Thread(target=self._run, name="orbit-heartbeat", daemon=True)
        self._thread.start()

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
        while not self._stop.wait(delay):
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
                self.instance = Instance.parse(self._transport.request("POST", INSTANCES, body=self._payload)[0])
                return 0.1
            if error.status == 409 and self._refresh():
                return 0.05
            raise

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
        self._thread.join()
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
