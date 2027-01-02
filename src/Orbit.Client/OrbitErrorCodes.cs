namespace Orbit.Client;

/// <summary>
/// 服务端错误码，用于和 <see cref="OrbitException.Code"/> 比较。每个错误码固定对应一个 HTTP 状态码。
/// 新版服务端可能返回此处没有的值，此时按状态码处理。
/// </summary>
public static class OrbitErrorCodes
{
    /// <summary>HTTP 400。服务端已关闭认证，无须登录。</summary>
    public const string AuthenticationDisabled = "authentication_disabled";

    /// <summary>HTTP 400。参数缺失、格式错误或超出取值范围。</summary>
    public const string InvalidRequest = "invalid_request";

    /// <summary>HTTP 400。配置正文不符合所选格式的语法，或含有空字符。</summary>
    public const string ConfigContentInvalid = "config_content_invalid";

    /// <summary>HTTP 401。缺少有效凭据，或会话已失效。</summary>
    public const string AuthenticationRequired = "authentication_required";

    /// <summary>HTTP 401。登录用户名或密码不正确。</summary>
    public const string InvalidCredentials = "invalid_credentials";

    /// <summary>HTTP 403。账号没有目标资源的相应权限。</summary>
    public const string PermissionDenied = "permission_denied";

    /// <summary>HTTP 403。操作只对管理员开放。</summary>
    public const string AdminRequired = "admin_required";

    /// <summary>HTTP 403。服务端只接受本机请求。</summary>
    public const string LocalAccessOnly = "local_access_only";

    /// <summary>HTTP 403。请求来自其他站点，或浏览器写请求缺少控制台标识。</summary>
    public const string CrossSiteRequest = "cross_site_request";

    /// <summary>HTTP 403。浏览器与服务端看到的协议不同，通常是 HTTPS 代理尚未登记。</summary>
    public const string ProxyNotTrusted = "proxy_not_trusted";

    /// <summary>HTTP 404。请求地址不对应任何接口。</summary>
    public const string EndpointNotFound = "endpoint_not_found";

    /// <summary>HTTP 404。配置不存在。</summary>
    public const string ConfigNotFound = "config_not_found";

    /// <summary>HTTP 404。历史修订不存在或已清理。</summary>
    public const string ConfigRevisionNotFound = "config_revision_not_found";

    /// <summary>HTTP 404。发布申请不存在。</summary>
    public const string ReleaseNotFound = "release_not_found";

    /// <summary>HTTP 404。实例不存在，或临时租约已过期。</summary>
    public const string InstanceNotFound = "instance_not_found";

    /// <summary>HTTP 404。应用不存在，或当前账号无权查看。</summary>
    public const string ApplicationNotFound = "application_not_found";

    /// <summary>HTTP 404。账号不存在。</summary>
    public const string AccountNotFound = "account_not_found";

    /// <summary>HTTP 404。命名空间不存在。</summary>
    public const string NamespaceNotFound = "namespace_not_found";

    /// <summary>HTTP 404。服务端节点不存在。</summary>
    public const string NodeNotFound = "node_not_found";

    /// <summary>HTTP 404。目标集群没有登记。</summary>
    public const string ClusterNotFound = "cluster_not_found";

    /// <summary>HTTP 405。接口不支持此请求方法。</summary>
    public const string MethodNotAllowed = "method_not_allowed";

    /// <summary>HTTP 408。请求正文未能及时传完。</summary>
    public const string RequestTimeout = "request_timeout";

    /// <summary>HTTP 409。期望的修订号已不是当前修订。</summary>
    public const string ConfigChanged = "config_changed";

    /// <summary>HTTP 409。候选内容与当前配置相同，不能提交申请。</summary>
    public const string ConfigUnchanged = "config_unchanged";

    /// <summary>HTTP 409。配置正在灰度，结束前不能直接修改。</summary>
    public const string ConfigCanaryActive = "config_canary_active";

    /// <summary>HTTP 409。集群强制审批，不接受直接变更。</summary>
    public const string ApprovalRequired = "approval_required";

    /// <summary>HTTP 409。配置数量或总字节数超过命名空间配额。</summary>
    public const string QuotaExceeded = "quota_exceeded";

    /// <summary>HTTP 409。申请的当前状态不支持该操作。</summary>
    public const string ReleaseStateConflict = "release_state_conflict";

    /// <summary>HTTP 409。当前账号不能处理这份申请，例如审核自己提交的申请。</summary>
    public const string ReleaseActorNotAllowed = "release_actor_not_allowed";

    /// <summary>HTTP 409。同一地址已有注册的实例。</summary>
    public const string InstanceExists = "instance_exists";

    /// <summary>HTTP 409。实例设置与期望的状态标记不一致。</summary>
    public const string InstanceChanged = "instance_changed";

    /// <summary>HTTP 409。不能改写实例的托管注册标识。</summary>
    public const string InstanceRegistrationLocked = "instance_registration_locked";

    /// <summary>HTTP 409。应用与期望的状态标记不一致，包括创建时已存在。</summary>
    public const string ApplicationChanged = "application_changed";

    /// <summary>HTTP 409。其他应用仍依赖此应用。</summary>
    public const string ApplicationInUse = "application_in_use";

    /// <summary>HTTP 409。依赖的应用不在同一命名空间。</summary>
    public const string ApplicationDependencyMissing = "application_dependency_missing";

    /// <summary>HTTP 409。服务已归属另一个应用。</summary>
    public const string ApplicationServiceTaken = "application_service_taken";

    /// <summary>HTTP 409。账号名已被使用。</summary>
    public const string AccountExists = "account_exists";

    /// <summary>HTTP 409。账号版本已不是当前版本。</summary>
    public const string AccountChanged = "account_changed";

    /// <summary>HTTP 409。账号已停用，不能签发凭据。</summary>
    public const string AccountDisabled = "account_disabled";

    /// <summary>HTTP 404。自定义角色不存在。</summary>
    public const string RoleNotFound = "role_not_found";

    /// <summary>HTTP 409。角色名已被使用。</summary>
    public const string RoleExists = "role_exists";

    /// <summary>HTTP 409。角色版本已不是当前版本。</summary>
    public const string RoleChanged = "role_changed";

    /// <summary>HTTP 409。仍有账号绑定此角色。</summary>
    public const string RoleInUse = "role_in_use";

    /// <summary>HTTP 409。命名空间中还有资源或活动申请。</summary>
    public const string NamespaceNotEmpty = "namespace_not_empty";

    /// <summary>HTTP 409。默认命名空间不能删除。</summary>
    public const string NamespaceProtected = "namespace_protected";

    /// <summary>HTTP 409。节点仍在线，不能退役。</summary>
    public const string NodeOnline = "node_online";

    /// <summary>HTTP 409。节点离线、版本过旧，或没有其他节点可以接收它的连接。</summary>
    public const string NodeNotMovable = "node_not_movable";

    /// <summary>HTTP 409。入口节点的发布策略、密钥或共识组与目标集群不同。</summary>
    public const string ClusterMismatch = "cluster_mismatch";

    /// <summary>HTTP 413。请求正文超过服务端上限。</summary>
    public const string RequestTooLarge = "request_too_large";

    /// <summary>HTTP 413。单条配置正文超过上限。</summary>
    public const string ConfigTooLarge = "config_too_large";

    /// <summary>HTTP 413。实例元数据超过上限。</summary>
    public const string MetadataTooLarge = "metadata_too_large";

    /// <summary>HTTP 415。请求正文不是 JSON。</summary>
    public const string UnsupportedMediaType = "unsupported_media_type";

    /// <summary>HTTP 429。登录请求过于频繁，或节点的请求和长连接超出流量上限。</summary>
    public const string RateLimited = "rate_limited";

    /// <summary>HTTP 500。未预期的服务端错误。</summary>
    public const string InternalError = "internal_error";

    /// <summary>HTTP 503。节点尚未加入集群，或正在迁出连接准备停止。</summary>
    public const string NodeNotReady = "node_not_ready";

    /// <summary>HTTP 503。数据库暂时不可用。</summary>
    public const string StorageUnavailable = "storage_unavailable";

    /// <summary>HTTP 503。未能确认数据库写入权，本次写入已回滚。</summary>
    public const string WriteNotConfirmed = "write_not_confirmed";
}
