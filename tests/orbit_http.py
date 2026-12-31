"""Orbit 黑盒测试共用的 HTTP 请求和响应校验。只向用例提供的本机地址发送请求。"""

import base64
import json
from pathlib import Path
import re
from urllib.error import HTTPError
from urllib.parse import urlencode
from urllib.request import build_opener, HTTPCookieProcessor, ProxyHandler, Request


API = "/api/v1"
INSTANCES = API + "/instances"
HEARTBEAT = INSTANCES + "/heartbeat"
SERVICES = API + "/services"
DISCOVERY = SERVICES + "/instances"
CONFIGS = API + "/configs"
HISTORY = CONFIGS + "/history"
WATCH = CONFIGS + "/watch"
OVERVIEW = API + "/overview"
CLUSTERS = API + "/clusters"
NAMESPACES = API + "/namespaces"
SESSION = API + "/session"
# 以文档为准校验每个错误响应，未登记的错误码或不一致的状态码都会使用例失败。
ERROR_CODES = {code: int(status) for code, status in re.findall(
    r"^\| `(\w+)` \| (\d{3}) \|", (Path(__file__).resolve().parents[1] / "docs" / "errors.md").read_text(encoding="utf-8"), re.M)}


def admin_account(directory):
    """没有设置管理员密码的服务端会自动生成，保存在数据目录中。"""
    return "admin", (Path(directory) / "admin-password").read_text(encoding="ascii").strip()


def request(base, method, path, values=None, *, status=200, token=None, account=None, cookies=None,
            headers=None, raw=None, code=None):
    """
    查询和删除通过 URL 传参。写入使用 JSON，raw 仅用于测试损坏的请求，code 是预期的错误码。
    account 是账号名和密码，优先于只有密码的 token。
    """
    fields = {"Accept": "application/json, application/problem+json"}
    handlers = [ProxyHandler({})]
    if cookies is not None:
        handlers.append(HTTPCookieProcessor(cookies))
        fields["X-Orbit"] = "console"
    elif account is not None:
        fields["Authorization"] = "Basic " + base64.b64encode(":".join(account).encode()).decode()
    elif token is not None:
        fields["Authorization"] = f"Bearer {token}"

    url, body = base + path, None
    if method in ("GET", "DELETE"):
        if values:
            url += "?" + urlencode(values)
    else:
        fields["Content-Type"] = "application/json"
        body = raw if raw is not None else json.dumps(
            values, ensure_ascii=False, allow_nan=False).encode("utf-8")
    fields.update(headers or {})
    req = Request(url, method=method, data=body, headers=fields)
    try:
        response = build_opener(*handlers).open(req, timeout=10)
    except HTTPError as error:
        response = error
    with response:
        actual = response.status
        content = response.read()
        kind = response.headers.get_content_type()
    label = f"{method} {path}"
    if status is not None and actual != status:
        raise AssertionError(f"{label} 预期 {status}，收到 {actual}，{content[:300].decode(errors='replace')}")
    if actual == 204:
        if content:
            raise AssertionError(f"{label} 的 204 响应不应包含正文")
        result = None
    else:
        if kind not in ("application/json", "application/problem+json"):
            raise AssertionError(f"{label} 收到非 JSON 响应 {kind}")
        result = json.loads(content)
        if actual >= 400 and (result.get("status") != actual or not result.get("detail")):
            raise AssertionError(f"{label} 的错误响应缺少正确的 status 或 detail")
        if actual >= 400 and ERROR_CODES.get(result.get("code")) != actual:
            raise AssertionError(f"{label} 的错误码 {result.get('code')} 与状态码 {actual} 不符合 docs/errors.md")
        if code is not None and result.get("code") != code:
            raise AssertionError(f"{label} 预期错误码 {code}，收到 {result.get('code')}")
    # 并发用例事先不知道哪次写入会成功，先验证响应，再由调用方比较两次状态。
    return actual if status is None else result
