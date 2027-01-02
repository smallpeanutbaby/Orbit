"""服务端返回的数据和错误。"""

from dataclasses import dataclass
from typing import Dict, Optional


class OrbitError(Exception):
    """请求失败。status 为 HTTP 状态码，0 表示没有收到响应。程序按 code 判断原因，message 只供阅读。"""

    def __init__(self, status: int, code: Optional[str], message: str):
        super().__init__(f"{message}（{status} {code or ''}）".replace(" ）", "）"))
        self.status = status
        self.code = code
        self.message = message

    @property
    def retryable(self) -> bool:
        """后台任务遇到网络故障、限流和服务端临时错误时继续重试，其余错误需要处理后才能恢复。"""
        return self.status in (0, 408, 429, 499) or self.status >= 500


@dataclass(frozen=True)
class Config:
    """
    一条配置。captured_at 不为空时，内容是服务端在数据库中断前保留的副本或本地快照，值为取得内容的 Unix 毫秒时间。
    local 为 True 时，内容来自本地应急文件，revision 由内容计算，不能用于更新或删除。
    """

    namespace: str
    group: str
    key: str
    format: str
    content: str
    revision: int
    modified_at: int
    captured_at: Optional[int] = None
    local: bool = False


@dataclass(frozen=True)
class Instance:
    """一个服务实例。只比较设置和健康状态，普通心跳不算变化。"""

    namespace: str
    group: str
    service: str
    zone: str
    ip: str
    port: int
    weight: float
    enabled: bool
    healthy: bool
    ephemeral: bool
    metadata: Dict[str, str]
    state_tag: str

    @property
    def address(self) -> str:
        """可以直接用于拼接 URL 的地址，IPv6 带方括号。"""
        return f"[{self.ip}]:{self.port}" if ":" in self.ip else f"{self.ip}:{self.port}"

    @staticmethod
    def parse(row: dict) -> "Instance":
        return Instance(row["namespaceId"], row["group"], row["service"], row["zone"], row["ip"], row["port"],
                        row["weight"], row["enabled"], row["healthy"], row["ephemeral"], row["metadata"], row["stateTag"])
