"""客户端入口。"""

import random
from typing import Callable, Dict, Iterable, List, Optional, Sequence, Tuple, Union

from .models import Config, Instance, OrbitError
from .overrides import NONE, Content, Gate, Overrides, select
from .registration import Registration
from .snapshots import Snapshots
from .subscription import ServiceFamily, ServiceView, Subscription
from .transport import API, Transport

CONFIGS = API + "/configs"
SERVICES = API + "/services"
IDENTITY = API + "/identity"


class OrbitClient:
    """访问一个 Orbit 集群。可以在多个线程中共用。"""

    def __init__(self, nodes: Union[str, Sequence[str]], username: Optional[str] = None, password: Optional[str] = None,
                 *, namespace: str = "public", group: str = "DEFAULT_GROUP", client_id: Optional[str] = None,
                 labels: Optional[Dict[str, str]] = None, app_id: Optional[str] = None, timeout: float = 5.0,
                 snapshot_dir: Optional[str] = None, empty_protection: bool = False, override_file: Optional[str] = None):
        """
        nodes 为同一集群的一个或多个根地址。username 和 password 是管理员为应用创建的账号和密码。
        client_id 和 labels 决定灰度发布时读到哪个版本，client_id 应在重启后保持不变。timeout 是单个节点的请求超时秒数。
        snapshot_dir 是本应用独占的目录，设置后保存加密的快照，Orbit 不可用时重启仍能读到最后的配置和实例列表。
        empty_protection 为 True 时，监听到的实例列表突然变空也继续使用最后一份，直到出现新的实例。
        override_file 是本地应急文件的路径，可以暂时不存在。Orbit 不可用时，运维在文件中写入服务地址和配置并打开开关，
        读取和监听就改用其中的内容。启动时文件已经存在但内容无效，抛出 ValueError。
        """
        self.namespace, self.group = namespace, group
        self._transport = Transport([nodes] if isinstance(nodes, str) else list(nodes), username, password, timeout)
        self._reader = {"clientId": client_id, "labels": _labels(labels)}
        self._app_id, self._protect = app_id, empty_protection
        self._snapshots = Snapshots(snapshot_dir, self._transport.nodes, username, password) if snapshot_dir else None
        self._overrides = Overrides(override_file) if override_file else None

    def _scope(self, group: Optional[str], namespace: Optional[str]) -> dict:
        return {"namespaceId": namespace or self.namespace, "group": group or self.group}

    # 配置

    def get_config(self, key: str, *, group: Optional[str] = None, namespace: Optional[str] = None) -> Config:
        """
        读取配置，不存在时抛出 status 为 404 的 OrbitError。所有节点都连不上数据库时返回服务端保留的副本，
        连不上任何节点时返回本地快照。
        """
        address = self._config_query(key, group, namespace)
        return self._local_configs(address, key).get(key.strip()) or self._live_config(address)

    def _live_config(self, address: dict) -> Config:
        return _config(*self._read("config", address, self._fetch_config))

    def _local_configs(self, address: dict, name: str, content: Optional[Content] = None) -> Dict[str, Config]:
        content = content or (self._overrides.current if self._overrides else NONE)
        return content.matching(content.configs, address["namespaceId"], address["group"], name.strip())

    def _config_query(self, key, group, namespace) -> dict:
        return dict(self._scope(group, namespace), key=key, **self._reader)

    def _read(self, kind: str, query: dict, fetch: Callable[[dict], Tuple[dict, Optional[int]]]) -> Tuple[dict, Optional[int]]:
        return self._snapshots.read(kind, query, lambda: fetch(query)) if self._snapshots else fetch(query)

    def _forget(self, kind: str, query: dict, error: Optional[Exception] = None) -> None:
        """内容已经改变或不再允许访问，快照不能继续使用。"""
        if self._snapshots and (error is None or getattr(error, "status", 0) in (401, 403, 404)):
            self._snapshots.drop(kind, query)

    def _fetch_config(self, query: dict) -> Tuple[dict, Optional[int]]:
        best = None
        for _ in self._transport.nodes:
            try:
                row, captured = self._transport.request("GET", CONFIGS, query)
            except OrbitError as error:
                if best and error.retryable:
                    break
                raise
            if captured is None:
                return row, None
            # 可能只有这个节点连不上数据库，先问其他节点。
            if best is None or captured > best[1]:
                best = row, captured
            self._transport.prefer_next()
        return best

    def put_config(self, key: str, content: str, *, format: str = "text", expected_revision: Optional[int] = None,
                   group: Optional[str] = None, namespace: Optional[str] = None) -> Config:
        """发布配置。expected_revision 为 0 时只允许新建，为正数时要求版本匹配，省略时不检查。"""
        body = dict(self._scope(group, namespace), key=key, content=content, format=format)
        if expected_revision is not None:
            body["expectedRevision"] = expected_revision
        config = _config(self._transport.request("PUT", CONFIGS, body=body)[0], None)
        self._forget("config", self._config_query(key, group, namespace))
        return config

    def delete_config(self, key: str, *, expected_revision: Optional[int] = None,
                      group: Optional[str] = None, namespace: Optional[str] = None) -> None:
        """删除配置。"""
        self._transport.request("DELETE", CONFIGS, dict(self._scope(group, namespace), key=key, expectedRevision=expected_revision))
        self._forget("config", self._config_query(key, group, namespace))

    def watch_config(self, key: str, handler: Callable[[Optional[Config]], None], *, group: Optional[str] = None,
                     namespace: Optional[str] = None, on_error: Optional[Callable[[Exception], None]] = None) -> Subscription:
        """
        在后台线程中监听配置，先通知当前内容，之后每次变化通知一次，删除或不存在时传入 None。
        启动时数据库不可用则先通知服务端保留的副本或本地快照，恢复后再通知变化。
        """
        delivered = None
        address = self._config_query(key, group, namespace)

        def deliver(config: Optional[Config]) -> None:
            nonlocal delivered
            revision = config.revision if config else 0
            if revision != delivered:
                delivered = revision
                gate.live(key.strip(), config)

        def receive(name: str, data: dict) -> None:
            if name == "config" and data["revision"] != delivered:
                deliver(self._announced(key, data["revision"], group, namespace))

        def disconnected() -> None:
            if delivered is None:
                try:
                    config = self._find(key, group, namespace)
                    if config:
                        deliver(config)
                except OrbitError:
                    pass  # 订阅会继续重连。

        def prepare() -> None:
            gate.start()
            # 启用快照时先读取一次，节点没有响应也能尽快用快照启动，不必等到订阅超时。
            if self._snapshots:
                disconnected()

        gate = Gate(self._overrides, lambda content: self._local_configs(address, key, content),
                    lambda _, config: subscription.notify(handler, config), lambda: subscription.closed)
        subscription = Subscription(self._transport, CONFIGS + "/stream", dict(address, appId=self._app_id), receive, disconnected, on_error,
                                    prepare=prepare,
                                    ended=lambda error: self._forget("config", address, error))
        return subscription.start()

    def _find(self, key: str, group: Optional[str], namespace: Optional[str]) -> Optional[Config]:
        try:
            return self._live_config(self._config_query(key, group, namespace))
        except OrbitError as error:
            if error.status == 404:
                return None
            raise

    def _announced(self, key: str, revision: int, group: Optional[str], namespace: Optional[str]) -> Optional[Config]:
        """读取刚收到通知的版本，修订号为零表示已经删除。"""
        if not revision:
            self._forget("config", self._config_query(key, group, namespace))
            return None
        config = self._find(key, group, namespace)
        if config and config.captured_at and config.revision != revision:
            raise OrbitError(0, None, "只读到了旧副本，稍后重试。")
        return config

    def watch_configs(self, pattern: str, handler: Callable[[str, Optional[Config]], None], *, group: Optional[str] = None,
                      namespace: Optional[str] = None, on_error: Optional[Callable[[Exception], None]] = None) -> Subscription:
        """
        监听键名符合模式的全部配置，例如 app-*.json。先逐个通知已有的配置，之后新建、修改和删除时各通知一次。
        handler 的参数是键名和内容，删除时内容为 None。断线重连后补发期间的变化。需要服务端 0.0.6 或更高版本。
        """
        delivered: Dict[str, int] = {}

        def update(key: str, revision: int) -> None:
            if revision == delivered.get(key, 0):
                return
            try:
                config = self._announced(key, revision, group, namespace)
            except OrbitError as error:
                # 只是这个配置不再允许读取，按删除通知，其余配置继续监听。
                if error.status != 403:
                    raise
                config = None
            known = delivered.pop(key, None)
            if config:
                delivered[key] = config.revision
            if config or known:
                gate.live(key, config)

        def receive(name: str, data: dict) -> None:
            if name == "config":
                update(data["key"], data["revision"])
            elif name == "configs":
                current = {item["key"]: item["revision"] for item in data["items"]}
                # 断线期间删除的配置不在列表中。
                for key in [key for key in delivered if key not in current]:
                    update(key, 0)
                failure = None
                for key, revision in current.items():
                    try:
                        update(key, revision)
                    except OrbitError as error:
                        # 一个配置损坏时先通知其余配置，再重新连接。服务端不可用时不必逐个尝试。
                        if error.status != 500:
                            raise
                        failure = error
                gate.synced(current)
                if failure:
                    raise failure

        def ended(error: Exception) -> None:
            for key in delivered:
                self._forget("config", self._config_query(key, group, namespace), error)

        query = dict(self._scope(group, namespace), pattern=pattern, appId=self._app_id, **self._reader)
        gate = Gate(self._overrides, lambda content: self._local_configs(query, pattern, content),
                    lambda key, config: subscription.notify(handler, key, config), lambda: subscription.closed)
        subscription = Subscription(self._transport, CONFIGS + "/stream", query, receive, lambda: None, on_error, prepare=gate.start, ended=ended)
        return subscription.start()

    # 服务

    def register(self, service: str, ip: str, port: int, *, zone: str = "DEFAULT", weight: float = 1,
                 metadata: Optional[Dict[str, str]] = None, group: Optional[str] = None, namespace: Optional[str] = None,
                 takeover_timeout: float = 60.0, on_error: Optional[Callable[[Exception], None]] = None,
                 remove_on_disconnect: bool = False) -> Registration:
        """
        注册实例并在后台续约。进程崩溃后马上重启时，最多等待 takeover_timeout 秒，直到旧租约过期。
        地址被其他进程占用、权限失效时停止续约，并通过 on_error 报告。
        remove_on_disconnect 为真时多保持一条连接，进程崩溃后注册中心在几秒内移除实例，不必等到租约过期。需要服务端 0.0.7 或更高版本。
        """
        address = dict(self._scope(group, namespace), service=service, zone=zone, ip=ip, port=port)
        return Registration(self._transport, address, {"weight": weight, "metadata": metadata or {}}, takeover_timeout, on_error,
                            remove_on_disconnect)

    def discover(self, service: str, *, zones: Optional[Iterable[str]] = None, available_only: bool = True,
                 group: Optional[str] = None, namespace: Optional[str] = None) -> List[Instance]:
        """
        查询实例，默认只返回可以接收流量的。保护阈值生效时也会包含不健康的实例。
        启用快照后，Orbit 不可用时返回最后一次查询或监听到的列表。
        """
        address = self._service(service, zones, available_only, group, namespace)
        local = self._local_services(address, service).get(service.strip())
        if local is not None:
            return local
        rows, _ = self._read("service", address,
                             lambda query: (self._transport.request("GET", SERVICES + "/instances", query)[0], None))
        return _instances(rows)

    def _local_services(self, address: dict, name: str, content: Optional[Content] = None) -> Dict[str, List[Instance]]:
        content = content or (self._overrides.current if self._overrides else NONE)
        found = content.matching(content.services, address["namespaceId"], address["group"], name.strip())
        return {service: select(items, address["zones"], address["availableOnly"] == "true") for service, items in found.items()}

    def watch_service(self, service: str, handler: Callable[[List[Instance]], None], *, zones: Optional[Iterable[str]] = None,
                      available_only: bool = True, group: Optional[str] = None, namespace: Optional[str] = None,
                      reconnect_grace: float = 10.0, on_error: Optional[Callable[[Exception], None]] = None) -> Subscription:
        """
        在后台线程中监听实例列表，每次变化都通知完整列表。断线期间保持原来的列表，
        重新连接后，原有实例在 reconnect_grace 秒内没有重新出现才移除。
        启用快照后，启动时 Orbit 不可用则先通知快照中的列表。
        """
        address = self._service(service, zones, available_only, group, namespace)
        unsaved = None
        gate = Gate(self._overrides, lambda content: self._local_services(address, service, content),
                    lambda _, items: subscription.notify(handler, items), lambda: subscription.closed)
        view = ServiceView(lambda items: gate.live(service.strip(), items), reconnect_grace, self._protect)

        def receive(name: str, data: dict) -> None:
            nonlocal unsaved
            if name == "service":
                unsaved = data
                view.receive(_instances(data))
            elif name == "ping":
                view.settle()
            # 注册中心刚恢复时列表可能不完整，等实例重新注册或宽限期结束后再保存。
            if self._snapshots and unsaved and view.settled:
                self._snapshots.save("service", address, unsaved, self._snapshots.ticket())
                unsaved = None

        def disconnected() -> None:
            saved = self._snapshots.load("service", address) if self._snapshots and not view.known else None
            if saved:
                view.restore(_instances(saved[0]))
            view.lose()

        def prepare() -> None:
            gate.start()
            if not self._snapshots:
                return
            # 节点没有响应时尽快使用快照，不必等到订阅超时。
            try:
                self._transport.request("GET", IDENTITY)
            except OrbitError as error:
                if error.retryable:
                    disconnected()

        query = dict(address, appId=self._app_id, clientId=self._reader["clientId"])
        subscription = Subscription(self._transport, SERVICES + "/stream", query, receive, disconnected, on_error,
                                    prepare=prepare,
                                    ended=lambda error: self._forget("service", address, error))
        return subscription.start()

    def watch_services(self, pattern: str, handler: Callable[[str, List[Instance]], None], *, zones: Optional[Iterable[str]] = None,
                       available_only: bool = True, group: Optional[str] = None, namespace: Optional[str] = None,
                       reconnect_grace: float = 10.0, on_error: Optional[Callable[[Exception], None]] = None) -> Subscription:
        """
        监听名称符合模式的全部服务，例如 order-*，之后新出现的服务也会通知。
        handler 的参数是服务名和它的完整实例列表，服务消失时列表为空。断线期间的处理与 watch_service 相同，
        但不使用本地快照。需要服务端 0.0.6 或更高版本。
        """
        query = dict(self._selection(zones, available_only, group, namespace), pattern=pattern,
                     appId=self._app_id, clientId=self._reader["clientId"])
        gate = Gate(self._overrides, lambda content: self._local_services(query, pattern, content),
                    lambda name, items: subscription.notify(handler, name, list(items)), lambda: subscription.closed, gone=())
        family = ServiceFamily(gate.live, reconnect_grace, self._protect)

        def receive(name: str, data: dict) -> None:
            if name == "service":
                family.receive(data["service"], _instances(data))
            elif name == "services":
                family.keep(data["names"])
                gate.synced(data["names"])
            elif name == "ping":
                family.settle()

        subscription = Subscription(self._transport, SERVICES + "/stream", query, receive, family.lose, on_error, prepare=gate.start)
        return subscription.start()

    def _service(self, service, zones, available_only, group, namespace) -> dict:
        return dict(self._selection(zones, available_only, group, namespace), service=service)

    def _selection(self, zones, available_only, group, namespace) -> dict:
        return dict(self._scope(group, namespace), zones=",".join(zones) if zones else None,
                    availableOnly="true" if available_only else "false")

    @staticmethod
    def pick(instances: Sequence[Instance]) -> Optional[Instance]:
        """按权重随机选择一个实例，没有可选的实例时返回 None。"""
        usable = [item for item in instances if item.enabled and item.weight > 0]
        return random.choices(usable, [item.weight for item in usable])[0] if usable else None


def _config(row: dict, captured: Optional[int]) -> Config:
    return Config(row["namespaceId"], row["group"], row["key"], row["format"], row["content"], row["revision"],
                  row["modifiedAt"], captured)


def _instances(rows: dict) -> List[Instance]:
    return [Instance.parse(row) for row in rows["items"]]


def _labels(labels: Optional[Dict[str, str]]) -> Optional[str]:
    for text in [part for pair in (labels or {}).items() for part in pair]:
        if not text or len(text) > 64 or text != text.strip() or "," in text or "=" in text:
            raise ValueError("标签名和值应为 1 到 64 个字符，不能有首尾空白、逗号或等号。")
    return ",".join(f"{name}={value}" for name, value in sorted((labels or {}).items())) or None
