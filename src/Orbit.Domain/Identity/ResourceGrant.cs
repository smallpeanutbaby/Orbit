using Orbit.Domain.Common;

namespace Orbit.Domain.Identity;

/// <summary>
/// 一条资源授权。空间必须精确指定，分组与资源名可分别使用单独的星号，
/// 所有条件都按同一条规则匹配，不能拼接多条规则的条件。
/// </summary>
public sealed record ResourceGrant(string NamespaceId, string Group, string Resource, string Name, string Access)
{
    /// <summary>验证所有字段，防止把缺失的资源名或拼错的权限当成通配符。</summary>
    public void Validate()
    {
        if (!ValidName(NamespaceId) || NamespaceId == "*" || !ValidName(Group) || !ValidName(Name))
            throw Fault.Invalid("须指定具体命名空间。分组和资源名可填 *。名称长度为 1 到 200，不能含控制字符或首尾空白。");
        if (Resource is not ("config" or "service"))
            throw Fault.Invalid("resource 须为 config 或 service。");
        if (Access is not ("read" or "write") && !(Resource == "config" && Access is ("metadata" or "approve")))
            throw Fault.Invalid("access 须为 read 或 write，配置另支持 metadata 和 approve。");
    }

    /// <summary>审批规则允许读取和处理他人的申请，不含写入。同一资源可以另有一条访问规则。</summary>
    internal bool Approves => Access == "approve";

    // 与资源入口采用相同的长度和控制字符约束，拒绝悄悄裁剪输入引起的授权范围变化。
    private static bool ValidName(string? value) =>
        value is { Length: > 0 and <= 200 } && value.Trim() == value && !value.Any(char.IsControl);

    /// <summary>判断是否覆盖此类型与分组的至少一个资源，供分页查询先缩小候选集。</summary>
    public bool Covers(string resource, string ns, string group) =>
        NamespaceId == ns && Resource == resource && (Group == "*" || Group == group);

    internal bool Matches(string resource, string ns, string group, string name) =>
        Covers(resource, ns, group) && (Name == "*" || Name == name);
}
