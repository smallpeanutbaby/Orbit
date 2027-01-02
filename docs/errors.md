# 错误码

[English](errors.en.md) · [HTTP API](api.md) · [C# SDK](client.md)

所有错误响应都使用 `application/problem+json`，其中 `code` 说明具体原因。例如用过期的修订号更新配置，会收到以下响应：

```json
{
  "type": "https://tools.ietf.org/html/rfc9110#section-15.5.10",
  "title": "Conflict",
  "status": 409,
  "detail": "配置已变化，请刷新后再提交。",
  "code": "config_changed"
}
```

- 程序按 `code` 判断原因。`detail` 只供操作人阅读，文字可能调整。
- 错误码发布后不会改名，也不会改变对应的状态码。
- 新版本可能增加错误码。遇到不认识的值，或响应没有 `code` 时，按 HTTP 状态码处理。旧版服务端和中间代理返回的错误没有 `code`。

C# SDK 通过 `OrbitException.Code` 提供错误码，[OrbitErrorCodes](../src/Orbit.Client/OrbitErrorCodes.cs) 包含下列全部常量：

```csharp
try
{
    await client.Configs.PutAsync(key, content, "json", expectedRevision: revision);
}
catch (OrbitException ex) when (ex.Code == OrbitErrorCodes.ConfigChanged)
{
    // 重新读取当前版本，合并后再提交。
}
catch (OrbitException ex) when (ex.Code == OrbitErrorCodes.ApprovalRequired)
{
    // 改为提交发布申请。
}
```

## 请求与访问

| 错误码 | 状态 | 原因与处理 |
| --- | --- | --- |
| `invalid_request` | 400 | 参数缺失、格式错误或超出范围。按 `detail` 修正请求，不要原样重试 |
| `authentication_disabled` | 400 | 服务端已关闭认证，无须登录 |
| `authentication_required` | 401 | 没有提供账号和密码，账号或密码不正确，或会话已失效。应用请核对接入账号，控制台请重新登录 |
| `invalid_credentials` | 401 | 登录用户名或密码不正确 |
| `permission_denied` | 403 | 账号没有目标资源的相应权限。联系管理员调整授权 |
| `admin_required` | 403 | 只有管理员可以操作。关闭认证时，账号管理和跨集群管理也返回此错误码 |
| `local_access_only` | 403 | 服务端只接受本机请求。远程访问须先设置 [`Orbit__AllowRemote`](settings.md) |
| `cross_site_request` | 403 | 请求来自其他站点，或使用 Cookie 的写请求缺少 `X-Orbit: console` |
| `proxy_not_trusted` | 403 | 浏览器使用 HTTPS，服务端收到的却是 HTTP。[登记可信代理](operations.md#通过-https-反向代理访问) |
| `endpoint_not_found` | 404 | 请求地址不对应任何接口。检查路径和服务端版本 |
| `method_not_allowed` | 405 | 接口不支持此请求方法 |
| `request_timeout` | 408 | 请求正文未能及时传完 |
| `request_too_large` | 413 | 请求正文超过服务端上限。分批提交 |
| `unsupported_media_type` | 415 | 写请求须使用 UTF-8 编码的 `application/json` |
| `rate_limited` | 429 | 登录过于频繁时，等待一分钟后再试。其他接口返回时，节点的请求或长连接超出了[流量上限](operations.md#限制节点的流量)，请求没有执行，可以换一个节点或稍后重试 |

## 配置与发布

| 错误码 | 状态 | 原因与处理 |
| --- | --- | --- |
| `config_content_invalid` | 400 | 正文不符合所选格式的语法，或含有空字符。`detail` 会指出行号 |
| `config_not_found` | 404 | 配置不存在 |
| `config_revision_not_found` | 404 | 历史修订不存在或已清理 |
| `release_not_found` | 404 | 发布申请不存在 |
| `config_changed` | 409 | 提交的修订号已过期，创建时表示配置已存在。重新读取并比较后再提交 |
| `config_unchanged` | 409 | 候选内容与当前配置相同，无须提交申请 |
| `config_canary_active` | 409 | 配置正在灰度，不能直接修改。先转为正式或撤销灰度。批准灰度时表示与[其他灰度](releases.md#同时灰度多个版本)冲突或已达上限，按提示处理 |
| `approval_required` | 409 | 集群强制审批。改为[提交发布申请](releases.md) |
| `quota_exceeded` | 409 | 配置数量或总字节数超过[命名空间配额](capacity.md) |
| `release_state_conflict` | 409 | 申请已结束，或当前状态不支持该操作。重新读取申请 |
| `release_actor_not_allowed` | 409 | 当前账号不能处理这份申请，例如审核自己提交的申请。换用其他账号 |
| `config_too_large` | 413 | 单条配置正文超过 256 KiB |

## 服务实例

| 错误码 | 状态 | 原因与处理 |
| --- | --- | --- |
| `instance_not_found` | 404 | 实例不存在，或临时租约已过期。心跳收到此错误码时重新注册 |
| `instance_exists` | 409 | 同一地址已有注册的实例。编辑现有实例，或等待旧租约到期 |
| `instance_changed` | 409 | `expectedState` 已过期。重新读取实例 |
| `instance_registration_locked` | 409 | 不能改写 SDK 托管实例的 `orbit.registration` |
| `metadata_too_large` | 413 | 实例元数据超过 16 KiB，或运维设置的元数据超过 4 KiB |

## 应用

| 错误码 | 状态 | 原因与处理 |
| --- | --- | --- |
| `application_not_found` | 404 | 应用不存在，或当前账号无权查看 |
| `application_changed` | 409 | `expectedState` 已过期，创建时表示应用已存在。重新读取应用 |
| `application_in_use` | 409 | 其他应用仍依赖此应用。先解除依赖再删除 |
| `application_dependency_missing` | 409 | 依赖的应用不在同一命名空间。先创建它 |
| `application_service_taken` | 409 | 服务已归属另一个应用。先解除原有关联 |

## 账号与角色

| 错误码 | 状态 | 原因与处理 |
| --- | --- | --- |
| `account_not_found` | 404 | 账号不存在 |
| `account_exists` | 409 | 账号名已被使用 |
| `account_changed` | 409 | 提交的 `version` 已过期。重新读取账号 |
| `account_disabled` | 409 | 账号已停用。先启用再更换密码 |
| `role_not_found` | 404 | 自定义角色不存在。绑定前先创建角色 |
| `role_exists` | 409 | 角色名已被使用 |
| `role_changed` | 409 | 提交的 `version` 已过期。重新读取角色 |
| `role_in_use` | 409 | 仍有账号绑定此角色。先解除绑定再删除 |

## 命名空间与集群

| 错误码 | 状态 | 原因与处理 |
| --- | --- | --- |
| `namespace_not_found` | 404 | 命名空间不存在 |
| `namespace_not_empty` | 409 | 空间中还有应用、服务、配置或活动申请。清空后再删除 |
| `namespace_protected` | 409 | 默认命名空间不能删除 |
| `node_not_found` | 404 | 服务端节点不存在 |
| `node_not_movable` | 409 | 节点离线、版本过旧，或没有其他在线节点可以接收它的长连接。启动其他节点后再迁移 |
| `node_online` | 409 | 节点仍在线。停止节点并等待离线后再退役 |
| `cluster_not_found` | 404 | 目标集群没有登记 |
| `cluster_mismatch` | 409 | 入口节点的发布策略、密钥或共识组与目标集群不同。改用目标集群的节点 |

## 服务端状态

| 错误码 | 状态 | 原因与处理 |
| --- | --- | --- |
| `internal_error` | 500 | 未预期的错误。用 `X-Trace-Id` 查找服务端日志 |
| `node_not_ready` | 503 | 节点尚未加入集群，或正在迁出连接准备停止。换用其他节点 |
| `storage_unavailable` | 503 | 数据库暂时不可用。稍后重试，写请求须先核对是否已生效 |
| `write_not_confirmed` | 503 | 未能确认数据库写入权，写入已回滚。检查[共识组](consensus.md) |
