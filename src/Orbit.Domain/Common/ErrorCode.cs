namespace Orbit.Domain.Common;

/// <summary>
/// 用例失败的稳定错误码。名称属于对外契约，发布后不能改名或更换类别，提示文案则可以调整。
/// 新增时同步 SDK 的 OrbitErrorCodes 和 docs/errors.md，契约测试会核对三处。
/// </summary>
public sealed class ErrorCode
{
    /// <summary>参数缺失、格式错误或超出取值范围。</summary>
    public static readonly ErrorCode InvalidRequest = new("invalid_request", Failure.Invalid);

    /// <summary>配置正文不符合所选格式的语法，或含有空字符。</summary>
    public static readonly ErrorCode ConfigContentInvalid = new("config_content_invalid", Failure.Invalid);

    /// <summary>配置不存在。</summary>
    public static readonly ErrorCode ConfigNotFound = new("config_not_found", Failure.Missing);

    /// <summary>历史修订不存在或已清理。</summary>
    public static readonly ErrorCode ConfigRevisionNotFound = new("config_revision_not_found", Failure.Missing);

    /// <summary>发布申请不存在。</summary>
    public static readonly ErrorCode ReleaseNotFound = new("release_not_found", Failure.Missing);

    /// <summary>实例不存在，或临时租约已过期。</summary>
    public static readonly ErrorCode InstanceNotFound = new("instance_not_found", Failure.Missing);

    /// <summary>应用不存在，或当前账号无权查看。</summary>
    public static readonly ErrorCode ApplicationNotFound = new("application_not_found", Failure.Missing);

    /// <summary>账号不存在。</summary>
    public static readonly ErrorCode AccountNotFound = new("account_not_found", Failure.Missing);

    /// <summary>自定义角色不存在。</summary>
    public static readonly ErrorCode RoleNotFound = new("role_not_found", Failure.Missing);

    /// <summary>命名空间不存在。</summary>
    public static readonly ErrorCode NamespaceNotFound = new("namespace_not_found", Failure.Missing);

    /// <summary>服务端节点不存在。</summary>
    public static readonly ErrorCode NodeNotFound = new("node_not_found", Failure.Missing);

    /// <summary>目标集群没有登记。</summary>
    public static readonly ErrorCode ClusterNotFound = new("cluster_not_found", Failure.Missing);

    /// <summary>期望的修订号已不是当前修订。</summary>
    public static readonly ErrorCode ConfigChanged = new("config_changed", Failure.Conflict);

    /// <summary>候选内容与当前配置相同，不能提交申请。</summary>
    public static readonly ErrorCode ConfigUnchanged = new("config_unchanged", Failure.Conflict);

    /// <summary>配置正在灰度，结束前不能直接修改。</summary>
    public static readonly ErrorCode ConfigCanaryActive = new("config_canary_active", Failure.Conflict);

    /// <summary>集群强制审批，不接受直接变更。</summary>
    public static readonly ErrorCode ApprovalRequired = new("approval_required", Failure.Conflict);

    /// <summary>配置数量或总字节数超过命名空间配额。</summary>
    public static readonly ErrorCode QuotaExceeded = new("quota_exceeded", Failure.Conflict);

    /// <summary>申请的当前状态不支持该操作。</summary>
    public static readonly ErrorCode ReleaseStateConflict = new("release_state_conflict", Failure.Conflict);

    /// <summary>当前账号不能处理这份申请，例如审核自己提交的申请。</summary>
    public static readonly ErrorCode ReleaseActorNotAllowed = new("release_actor_not_allowed", Failure.Conflict);

    /// <summary>同一地址已有注册的实例。</summary>
    public static readonly ErrorCode InstanceExists = new("instance_exists", Failure.Conflict);

    /// <summary>实例设置与期望的状态标记不一致。</summary>
    public static readonly ErrorCode InstanceChanged = new("instance_changed", Failure.Conflict);

    /// <summary>不能改写实例的托管注册标识。</summary>
    public static readonly ErrorCode InstanceRegistrationLocked = new("instance_registration_locked", Failure.Conflict);

    /// <summary>应用与期望的状态标记不一致，包括创建时已存在。</summary>
    public static readonly ErrorCode ApplicationChanged = new("application_changed", Failure.Conflict);

    /// <summary>其他应用仍依赖此应用。</summary>
    public static readonly ErrorCode ApplicationInUse = new("application_in_use", Failure.Conflict);

    /// <summary>依赖的应用不在同一命名空间。</summary>
    public static readonly ErrorCode ApplicationDependencyMissing = new("application_dependency_missing", Failure.Conflict);

    /// <summary>服务已归属另一个应用。</summary>
    public static readonly ErrorCode ApplicationServiceTaken = new("application_service_taken", Failure.Conflict);

    /// <summary>账号名已被使用。</summary>
    public static readonly ErrorCode AccountExists = new("account_exists", Failure.Conflict);

    /// <summary>账号版本已不是当前版本。</summary>
    public static readonly ErrorCode AccountChanged = new("account_changed", Failure.Conflict);

    /// <summary>账号已停用，不能签发凭据。</summary>
    public static readonly ErrorCode AccountDisabled = new("account_disabled", Failure.Conflict);

    /// <summary>角色名已被使用。</summary>
    public static readonly ErrorCode RoleExists = new("role_exists", Failure.Conflict);

    /// <summary>角色版本已不是当前版本。</summary>
    public static readonly ErrorCode RoleChanged = new("role_changed", Failure.Conflict);

    /// <summary>仍有账号绑定此角色。</summary>
    public static readonly ErrorCode RoleInUse = new("role_in_use", Failure.Conflict);

    /// <summary>命名空间中还有资源或活动申请。</summary>
    public static readonly ErrorCode NamespaceNotEmpty = new("namespace_not_empty", Failure.Conflict);

    /// <summary>默认命名空间不能删除。</summary>
    public static readonly ErrorCode NamespaceProtected = new("namespace_protected", Failure.Conflict);

    /// <summary>节点仍在线，不能退役。</summary>
    public static readonly ErrorCode NodeOnline = new("node_online", Failure.Conflict);

    /// <summary>节点离线、版本过旧，或没有其他节点可以接收它的连接。</summary>
    public static readonly ErrorCode NodeNotMovable = new("node_not_movable", Failure.Conflict);

    /// <summary>入口节点的发布策略、密钥或共识组与目标集群不同。</summary>
    public static readonly ErrorCode ClusterMismatch = new("cluster_mismatch", Failure.Conflict);

    /// <summary>单条配置正文超过上限。</summary>
    public static readonly ErrorCode ConfigTooLarge = new("config_too_large", Failure.TooLarge);

    /// <summary>实例元数据超过上限。</summary>
    public static readonly ErrorCode MetadataTooLarge = new("metadata_too_large", Failure.TooLarge);

    /// <summary>未能确认数据库写入权，本次写入已回滚。</summary>
    public static readonly ErrorCode WriteNotConfirmed = new("write_not_confirmed", Failure.Unavailable);

    /// <summary>数据库暂时不可用，中断期间不能执行此操作。</summary>
    public static readonly ErrorCode StorageUnavailable = new("storage_unavailable", Failure.Unavailable);

    private ErrorCode(string name, Failure kind) => (Name, Kind) = (name, kind);

    /// <summary>响应中的 code 字段。</summary>
    public string Name { get; }

    /// <summary>所属类别，由传输层映射为状态码。</summary>
    public Failure Kind { get; }
}
