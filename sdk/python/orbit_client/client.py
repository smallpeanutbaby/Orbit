"""客户端入口。"""

import random
from typing import Callable, Dict, Iterable, List, Optional, Sequence, Union

from .models import Config, Instance, OrbitError
from .registration import Registration
from .subscription import ServiceView, Subscription
from .transport import API, Transport

CONFIGS = API + "/configs"
SERVICES = API + "/services"


class OrbitClient:
    """访问一个 Orbit 集群。可以在多个线程中共用。"""

    def __init__(self, nodes: Union[str, Sequence[str]], username: Optional[str] = None, password: Optional[str] = None,
                 *, namespace: str = "public", group: str = "DEFAULT_GROUP", client_id: Optional[str] = None,
                 labels: Optional[Dict[str, str]] = None, app_id: Optional[str] = None, timeout: float = 5.0):
        """
        nodes 为同一集群的一个或多个根地址。username 和 password 是管理员为应用创建的账号和密码。
        client_id 和 labels 决定灰度发布时读到哪个版本，client_id 应在重启后保持不变。timeout 是单个节点的请求超时秒数。
        """
        self.namespace, self.group = namespace, group
        self._transport = Transport([nodes] if isinstance(nodes, str) else list(nodes), username, password, timeout)
        self._reader = {"clientId": client_id, "labels": _labels(labels)}
        self._app_id = app_id

    def _scope(self, group: Optional[str], namespace: Optional[str]) -> dict:
        return {"namespaceId": namespace or self.namespace, "group": group or self.group}

    # 配置

    def get_config(self, key: str, *, group: Optional[str] = None, namespace: Optional[str] = None) -> Config:
        """读取配置，不存在时抛出 status 为 404 的 OrbitError。所有节点都连不上数据库时返回服务端保留的副本。"""
        query = dict(self._scope(group, namespace), key=key, **self._reader)
        best = None
        for _ in self._transport.nodes:
            try:
                row, captured = self._transport.request("GET", CONFIGS, query)
            except OrbitError as error:
                if best and error.retryable:
                    break
                raise
            config = _config(row, captured)
            if captured is None:
                return config
            # 可能只有这个节点连不上数据库，先问其他节点。
            if best is None or captured > best.captured_at:
                best = config
            self._transport.prefer_next()
        return best

    def put_config(self, key: str, content: str, *, format: str = "text", expected_revision: Optional[int] = None,
                   group: Optional[str] = None, namespace: Optional[str] = None) -> Config:
        """发布配置。expected_revision 为 0 时只允许新建，为正数时要求版本匹配，省略时不检查。"""
        body = dict(self._scope(group, namespace), key=key, content=content, format=format)
        if expected_revision is not None:
            body["expectedRevision"] = expected_revision
        return _config(self._transport.request("PUT", CONFIGS, body=body)[0], None)

    def delete_config(self, key: str, *, expected_revision: Optional[int] = None,
                      group: Optional[str] = None, namespace: Optional[str] = None) -> None:
        """删除配置。"""
        self._transport.request("DELETE", CONFIGS, dict(self._scope(group, namespace), key=key, expectedRevision=expected_revision))

    def watch_config(self, key: str, handler: Callable[[Optional[Config]], None], *, group: Optional[str] = None,
                     namespace: Optional[str] = None, on_error: Optional[Callable[[Exception], None]] = None) -> Subscription:
        """
        在后台线程中监听配置，先通知当前内容，之后每次变化通知一次，删除或不存在时传入 None。
        启动时数据库不可用则先通知服务端保留的副本，恢复后再通知变化。
        """
        delivered = None

        def deliver(config: Optional[Config]) -> None:
            nonlocal delivered
            revision = config.revision if config else 0
            if revision != delivered:
                delivered = revision
                subscription.notify(handler, config)

        def read() -> Optional[Config]:
            try:
                return self.get_config(key, group=group, namespace=namespace)
            except OrbitError as error:
                if error.status == 404:
                    return None
                raise

        def receive(name: str, data: dict) -> None:
            if name != "config" or data["revision"] == delivered:
                return
            config = read() if data["revision"] else None
            if config and config.captured_at and config.revision != data["revision"]:
                raise OrbitError(0, None, "只读到了旧副本，稍后重试。")
            deliver(config)

        def disconnected() -> None:
            if delivered is None:
                try:
                    config = read()
                    if config:
                        deliver(config)
                except OrbitError:
                    pass  # 订阅会继续重连。

        query = dict(self._scope(group, namespace), key=key, appId=self._app_id, **self._reader)
        subscription = Subscription(self._transport, CONFIGS + "/stream", query, receive, disconnected, on_error)
        return subscription.start()

    # 服务

    def register(self, service: str, ip: str, port: int, *, zone: str = "DEFAULT", weight: float = 1,
                 metadata: Optional[Dict[str, str]] = None, group: Optional[str] = None, namespace: Optional[str] = None,
                 takeover_timeout: float = 60.0, on_error: Optional[Callable[[Exception], None]] = None) -> Registration:
        """
        注册实例并在后台续约。进程崩溃后马上重启时，最多等待 takeover_timeout 秒，直到旧租约过期。
        地址被其他进程占用、权限失效时停止续约，并通过 on_error 报告。
        """
        address = dict(self._scope(group, namespace), service=service, zone=zone, ip=ip, port=port)
        return Registration(self._transport, address, {"weight": weight, "metadata": metadata or {}}, takeover_timeout, on_error)

    def discover(self, service: str, *, zones: Optional[Iterable[str]] = None, available_only: bool = True,
                 group: Optional[str] = None, namespace: Optional[str] = None) -> List[Instance]:
        """查询实例，默认只返回可以接收流量的。保护阈值生效时也会包含不健康的实例。"""
        rows = self._transport.request("GET", SERVICES + "/instances", self._service(service, zones, available_only, group, namespace))[0]
        return [Instance.parse(row) for row in rows["items"]]

    def watch_service(self, service: str, handler: Callable[[List[Instance]], None], *, zones: Optional[Iterable[str]] = None,
                      available_only: bool = True, group: Optional[str] = None, namespace: Optional[str] = None,
                      reconnect_grace: float = 10.0, on_error: Optional[Callable[[Exception], None]] = None) -> Subscription:
        """
        在后台线程中监听实例列表，每次变化都通知完整列表。断线期间保持原来的列表，
        重新连接后，原有实例在 reconnect_grace 秒内没有重新出现才移除。
        """
        view = ServiceView(lambda items: subscription.notify(handler, items), reconnect_grace)

        def receive(name: str, data: dict) -> None:
            if name == "service":
                view.receive([Instance.parse(row) for row in data["items"]])
            elif name == "ping":
                view.settle()

        query = dict(self._service(service, zones, available_only, group, namespace),
                     appId=self._app_id, clientId=self._reader["clientId"])
        subscription = Subscription(self._transport, SERVICES + "/stream", query, receive, view.lose, on_error)
        return subscription.start()

    def _service(self, service, zones, available_only, group, namespace) -> dict:
        return dict(self._scope(group, namespace), service=service, zones=",".join(zones) if zones else None,
                    availableOnly="true" if available_only else "false")

    @staticmethod
    def pick(instances: Sequence[Instance]) -> Optional[Instance]:
        """按权重随机选择一个实例，没有可选的实例时返回 None。"""
        usable = [item for item in instances if item.enabled and item.weight > 0]
        return random.choices(usable, [item.weight for item in usable])[0] if usable else None


def _config(row: dict, captured: Optional[int]) -> Config:
    return Config(row["namespaceId"], row["group"], row["key"], row["format"], row["content"], row["revision"],
                  row["modifiedAt"], captured)


def _labels(labels: Optional[Dict[str, str]]) -> Optional[str]:
    for text in [part for pair in (labels or {}).items() for part in pair]:
        if not text or len(text) > 64 or text != text.strip() or "," in text or "=" in text:
            raise ValueError("标签名和值应为 1 到 64 个字符，不能有首尾空白、逗号或等号。")
    return ",".join(f"{name}={value}" for name, value in sorted((labels or {}).items())) or None
