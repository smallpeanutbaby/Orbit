using Orbit.Domain.Identity;

namespace Orbit.Application.Naming;

/// <summary>数据库分页之前先把授权映射到当前分组的服务名集合。</summary>
public sealed record ServiceFilter(string NamespaceId, string Group, int Page, int PageSize, Permissions Permissions)
{
    /// <summary>返回 null 表示允许全部名称，空数组表示无权限。使用精确匹配，服务名中的特殊字符视为普通字符。</summary>
    public string[]? AllowedNames()
    {
        if (Permissions.FullAccess) return null;
        var names = Permissions.Grants.Where(g => g.Covers("service", NamespaceId, Group))
            .Select(g => g.Name).Distinct(StringComparer.Ordinal).ToArray();
        return names.Contains("*") ? null : names;
    }
}
