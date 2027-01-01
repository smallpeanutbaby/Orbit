using Orbit.Domain.Configuration;
using Orbit.Domain.Identity;
using Orbit.Domain.Naming;

namespace Orbit.Security;

/// <summary>业务端点只授权一次解析后的结构化资源键，授权与查询必须使用同一份键。</summary>
public static class RequestScope
{
    /// <summary>取得中间件解析的目标集群与实际操作人，供应用层审计。</summary>
    public static UserScope Scope(this HttpRequest request) =>
        (UserScope)request.HttpContext.Items[typeof(UserScope)]!;

    /// <summary>获取当前账号的授权快照，供集合查询限制结果范围。</summary>
    public static Permissions Permissions(this HttpRequest request) =>
        (Permissions)request.HttpContext.Items[typeof(Permissions)]!;

    /// <summary>在读取正文、历史、监听或更改配置前执行逐键检查。</summary>
    public static void Demand(this HttpRequest request, ConfigKey key, bool write = false) =>
        Require(request.Permissions().Allows(key, write));

    /// <summary>批准、驳回和全量发布须有审批权限。撤销只要求能写入或审批，能否撤销由申请核对操作人。</summary>
    public static void DemandDecision(this HttpRequest request, ConfigKey key, string action)
    {
        var permissions = request.Permissions();
        if (!permissions.AllowsApproval(key) && !(action == "cancel" && permissions.Allows(key, write: true)))
            throw new ApiError(ApiErrorCode.PermissionDenied, "没有审批此配置的权限。");
    }

    /// <summary>实例操作统一按所属服务进行授权，包括心跳和注销。</summary>
    public static void Demand(this HttpRequest request, ServiceKey key, bool write = false) =>
        Require(request.Permissions().Allows(key, write));

    /// <summary>校验概览请求所在空间。仍须按各资源规则裁剪实际数据。</summary>
    public static void DemandNamespace(this HttpRequest request, string ns) =>
        Require(request.Permissions().AllowsNamespace(ns));

    /// <summary>校验服务目录所在分组。列表仍须逐服务限定范围。</summary>
    public static void DemandServices(this HttpRequest request, string ns, string group) =>
        Require(request.Permissions().AllowsServices(ns, group));

    /// <summary>校验按模式监听配置的分组。推送内容仍须逐键过滤。</summary>
    public static void DemandConfigs(this HttpRequest request, string ns, string group) =>
        Require(request.Permissions().AllowsConfigs(ns, group));

    private static void Require(bool granted)
    {
        if (!granted) throw new ApiError(ApiErrorCode.PermissionDenied, "没有该资源的访问权限。");
    }
}
