using Dapper;
using Orbit.Domain.Identity;

namespace Orbit.Infrastructure.Persistence;

/// <summary>将资源授权映射为参数化谓词，在总数、翻页和导出前限制可见行。</summary>
internal static class ConfigVisibility
{
    /// <summary>某条授权的分组与键必须同时成立。不同授权之间只作并集。</summary>
    public static string Filter(Permissions permissions, string ns, DynamicParameters args, bool includeMetadata)
    {
        if (permissions.FullAccess) return "";
        var clauses = new List<string>();
        foreach (var rule in permissions.Grants)
        {
            if (rule.NamespaceId != ns || rule.Resource != "config" || !includeMetadata && rule.Access == "metadata")
                continue;
            var n = clauses.Count;
            var predicates = new List<string>();
            if (rule.Group != "*")
            {
                args.Add($"group{n}", rule.Group);
                predicates.Add($"grp=@group{n}");
            }
            if (rule.Name != "*")
            {
                args.Add($"name{n}", rule.Name);
                predicates.Add($"data_id=@name{n}");
            }
            if (predicates.Count == 0) return "";
            clauses.Add("(" + string.Join(" AND ", predicates) + ")");
        }
        return clauses.Count == 0 ? " AND 1=0" : " AND (" + string.Join(" OR ", clauses) + ")";
    }
}
