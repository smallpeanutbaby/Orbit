using Orbit.Domain.Common;
using Orbit.Domain.Configuration;
using Orbit.Domain.Naming;

namespace Orbit.Domain.Identity;

/// <summary>请求的权限快照。角色决定操作上限，动态账号还须命中具体资源授权。</summary>
public sealed class Permissions
{
    /// <summary>一个账号直接获得的规则与角色规则的合计上限，避免查询条件过长。</summary>
    public const int MaxCombined = 256;

    private Permissions(string role, IReadOnlyList<ResourceGrant> grants)
    {
        Role = role;
        Grants = grants;
    }

    /// <summary>供控制台展示和入口粗粒度检查的角色，动态账号只能取得 reader、approver 或 writer。</summary>
    public string Role { get; }

    /// <summary>动态账号的授权列表。固定角色没有资源限制，仍受角色读写约束。</summary>
    public IReadOnlyList<ResourceGrant> Grants { get; }

    /// <summary>固定角色可访问所有命名空间内的资源，写操作仍需单独校验角色。</summary>
    public bool FullAccess => Grants.Count == 0;

    /// <summary>初次进入控制台时选取有权限的首个空间。</summary>
    public string DefaultNamespace => FullAccess ? "public" : Grants[0].NamespaceId;

    /// <summary>仅供已通过部署令牌验证的身份和本机模式使用。</summary>
    public static Permissions BuiltIn(string role) => role is "admin" or "writer" or "reader"
        ? new(role, Array.Empty<ResourceGrant>())
        : throw Fault.Invalid("未知的部署角色。");

    /// <summary>校验规则并复制为只读列表。空列表不会回退为固定角色。</summary>
    public static Permissions Scoped(IReadOnlyList<ResourceGrant>? grants)
    {
        if (grants is not { Count: >= 1 and <= 64 })
            throw Fault.Invalid("grants 必须含有 1 到 64 条授权。");
        var rules = grants.ToArray();
        foreach (var rule in rules)
        {
            if (rule is null) throw Fault.Invalid("授权条目不能为 null。");
            rule.Validate();
        }
        if (rules.DistinctBy(g => (g.NamespaceId, g.Group, g.Resource, g.Name, g.Approves)).Count() != rules.Length)
            throw Fault.Invalid("同一空间、分组、类型和资源名只能授权一次，审批权限可以另加一条。");
        return Of(rules);
    }

    /// <summary>合并已经分别校验过的规则。不同来源可以重复授权同一资源，取其中较大的权限。</summary>
    public static Permissions Combine(IReadOnlyList<ResourceGrant> direct, IReadOnlyList<ResourceGrant> inherited)
    {
        ResourceGrant[] rules = [.. direct.Concat(inherited).Distinct()];
        // 空列表代表不受限制的部署角色，动态账号绝不能落入这种情况。
        return rules.Length > 0 ? Of(rules) : throw new InvalidOperationException("账号没有任何授权。");
    }

    private static Permissions Of(ResourceGrant[] rules) => new(
        rules.Any(r => r.Access == "write") ? "writer" : rules.Any(r => r.Approves) ? "approver" : "reader", Array.AsReadOnly(rules));

    /// <summary>此账号是否能在指定空间查看授权范围内的资源。</summary>
    public bool AllowsNamespace(string ns) => FullAccess || Grants.Any(g => g.NamespaceId == ns);

    /// <summary>此账号是否可列出指定分组的服务，列表内容仍须按服务名过滤。</summary>
    public bool AllowsServices(string ns, string group) => FullAccess || Grants.Any(g => g.Covers("service", ns, group));

    /// <summary>此账号是否可读取指定分组的部分配置正文，按模式监听时仍须按配置键过滤。</summary>
    public bool AllowsConfigs(string ns, string group) => FullAccess || Grants.Any(g => g.Covers("config", ns, group) && Reads(g));

    /// <summary>仅判断能否列出配置元数据，不能由此推断可读正文或历史。</summary>
    public bool AllowsMetadata(ConfigKey key) =>
        FullAccess || Grants.Any(g => g.Matches("config", key.NamespaceId, key.Group, key.Name));

    /// <summary>判断能否读取配置正文、历史和监听变化，或者写入此配置。</summary>
    public bool Allows(ConfigKey key, bool write = false) =>
        Allows("config", key.NamespaceId, key.Group, key.Name, write);

    /// <summary>判断能否审批此配置的申请。部署角色中只有管理员可以，动态账号须有单独的审批授权。</summary>
    public bool AllowsApproval(ConfigKey key) => FullAccess
        ? Role == "admin"
        : Grants.Any(g => g.Approves && g.Matches("config", key.NamespaceId, key.Group, key.Name));

    /// <summary>同一服务下所有实例共享此服务的读写授权。</summary>
    public bool Allows(ServiceKey key, bool write = false) =>
        Allows("service", key.NamespaceId, key.GroupName, key.ServiceName, write);

    private bool Allows(string resource, string ns, string group, string name, bool write) =>
        FullAccess ? !write || Role != "reader" : Grants.Any(g =>
            g.Matches(resource, ns, group, name) && (g.Access == "write" || (!write && Reads(g))));

    // 只有元数据权限时不能得知正文的变化。
    private static bool Reads(ResourceGrant grant) => grant.Access is "read" or "write" or "approve";
}
