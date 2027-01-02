"""后台订阅。断线后自动重连，期间保持最后收到的内容不变。"""

import logging
import random
import threading
import time
from typing import Callable, Optional

from .models import OrbitError
from .transport import Moved

log = logging.getLogger("orbithub_client")

# 节点重启时所有订阅者同时断开，首次重连就要在较长的范围内错开，避免同时取回完整列表。
FIRST_DELAY, MAX_DELAY = 2.0, 10.0


class Subscription:
    """一个后台订阅。error 不为空表示订阅因权限等原因结束，不会再收到变化。"""

    def __init__(self, transport, path: str, query: dict, receive: Callable[[str, dict], None],
                 disconnected: Callable[[], None], on_error: Optional[Callable[[Exception], None]],
                 prepare: Callable[[], None] = lambda: None, ended: Callable[[Exception], None] = lambda _: None):
        self.error: Optional[Exception] = None
        self._transport, self._path, self._query = transport, path, query
        self._receive, self._disconnected, self._on_error = receive, disconnected, on_error
        self._prepare, self._ended = prepare, ended
        self._stop = threading.Event()

    def start(self) -> "Subscription":
        """通知中会用到订阅对象，建立完成后才能启动线程。"""
        threading.Thread(target=self._run, name="orbit-watch", daemon=True).start()
        return self

    def close(self) -> None:
        """停止订阅。返回后不再开始新的回调，连接在下一次收到数据时关闭。"""
        self._stop.set()

    @property
    def closed(self) -> bool:
        return self._stop.is_set()

    def __enter__(self):
        return self

    def __exit__(self, *_):
        self.close()

    def notify(self, handler: Callable, *values) -> None:
        """回调中的异常只影响这一次通知，订阅继续。"""
        if self.closed:
            return
        try:
            handler(*values)
        except Exception as error:  # noqa: BLE001 回调由应用提供
            self.report(error)

    def report(self, error: Exception) -> None:
        if self._on_error:
            self._on_error(error)
        else:
            log.error("Orbit 订阅出错：%s", error, exc_info=error)

    def _run(self) -> None:
        delay = FIRST_DELAY
        self._prepare()
        while not self.closed:
            try:
                for name, data in self._transport.events(self._path, self._query):
                    if self.closed:
                        return
                    self._receive(name, data)
                    delay = FIRST_DELAY
            except Moved as moved:
                if self.closed:
                    return
                self._disconnected()
                self._stop.wait(random.uniform(0, min(MAX_DELAY, moved.within)))
                continue
            except Exception as error:  # noqa: BLE001 后台线程不能无声退出
                if self.closed:
                    return
                if not (isinstance(error, OrbitError) and error.retryable):
                    self._ended(error)
                    self.error = error
                    self._stop.set()
                    self.report(error)
                    return
                self._transport.prefer_next()
                self._disconnected()
            self._stop.wait(random.uniform(0.1, delay))
            delay = min(MAX_DELAY, delay * 2)


class ServiceView:
    """把事件流转换为可以持续用于转发的实例列表。"""

    def __init__(self, deliver: Callable, grace: float, protect: bool = False):
        self._deliver, self._grace, self._protect = deliver, grace, protect
        self._protecting = False
        self._shown = None
        self._live, self._retained = [], []
        self._lost = False
        self._deadline = 0.0

    @property
    def known(self) -> bool:
        """已经有可以使用的列表。"""
        return self._shown is not None

    @property
    def settled(self) -> bool:
        """列表与注册中心一致，连接没有断开，没有等待重新注册的实例，也没有启用推空保护。"""
        return not self._lost and not self._retained and not self._protecting

    def restore(self, items: list) -> None:
        """启动时使用快照中的列表，效果与断线前收到过它相同。"""
        self._shown = items
        self._deliver(list(items))

    def lose(self) -> None:
        self._lost = self._shown is not None

    def receive(self, live: list) -> None:
        if self._lost:
            # 注册中心停机期间无法续约，恢复后的第一份列表会缺少仍在运行、尚未重新注册的实例。
            self._lost = False
            self._retained = list(self._shown)
            self._deadline = time.monotonic() + self._grace
        self._live = live
        known = {(i.zone, i.ip, i.port) for i in live}
        self._retained = [i for i in self._retained if (i.zone, i.ip, i.port) not in known]
        self.settle()

    def settle(self) -> None:
        """宽限期内没有重新出现的实例确实已经下线。每次收到事件时检查，包括 ping。"""
        if self._retained and time.monotonic() >= self._deadline:
            self._retained = []
        current = self._live + self._retained
        # 推空保护：全部实例同时消失时，多半是注册中心或网络的问题，继续使用最后一份列表。
        protecting = self._protect and not current and bool(self._shown)
        if protecting and not self._protecting:
            log.warning("收到空的实例列表，推空保护继续使用最后的 %d 个实例", len(self._shown))
        self._protecting = protecting
        if not protecting and current != self._shown:
            self._shown = current
            self._deliver(list(current))


class ServiceFamily:
    """按模式订阅的全部服务，每个服务各有一份列表。"""

    def __init__(self, deliver: Callable[[str, list], None], grace: float, protect: bool = False):
        self._deliver, self._grace, self._protect = deliver, grace, protect
        self._views, self._names = {}, set()

    def receive(self, service: str, live: list) -> None:
        view = self._views.get(service)
        if view is None:
            view = self._views[service] = ServiceView(lambda items: self._deliver(service, items), self._grace, self._protect)
        view.receive(live)

    def keep(self, names: list) -> None:
        """名称列表之外的服务已经没有实例。刚重新连接时，它们可能只是尚未重新注册。"""
        self._names = set(names)
        for service, view in self._views.items():
            if service not in self._names:
                view.receive([])
        self.settle()

    def settle(self) -> None:
        for service, view in list(self._views.items()):
            view.settle()
            if view.settled and service not in self._names:
                del self._views[service]

    def lose(self) -> None:
        for view in self._views.values():
            view.lose()
