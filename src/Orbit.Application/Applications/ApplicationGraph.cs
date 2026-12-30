using Orbit.Domain.Applications;
using Orbit.Domain.Identity;

namespace Orbit.Application.Applications;

/// <summary>同一空间的可见应用和直接依赖。返回边集以支持循环依赖，避免递归展开导致无限循环。</summary>
public sealed record ApplicationGraph(ManagedApplication[] Items, ApplicationEdge[] Edges)
{
    /// <summary>先裁剪未授权的关联，再剔除隐藏节点和指向它们的边。只有管理员可查看服务账号关联。</summary>
    public static ApplicationGraph Visible(IEnumerable<ManagedApplication> apps, Permissions permissions)
    {
        var visible = new List<ManagedApplication>();
        foreach (var app in apps)
        {
            var services = app.Services.Where(link => permissions.Allows(link.Address(app.NamespaceId))).ToArray();
            var configs = app.Configs.Where(link => permissions.AllowsMetadata(link.Address(app.NamespaceId))).ToArray();
            if (!permissions.FullAccess && services.Length == 0 && configs.Length == 0) continue;
            visible.Add(app with
            {
                Services = services,
                Configs = configs,
                Accounts = permissions.Role == "admin" ? app.Accounts : []
            });
        }
        var codes = visible.Select(a => a.Code).ToHashSet(StringComparer.Ordinal);
        var items = visible.Select(a => a with { DependsOn = a.DependsOn.Where(codes.Contains).ToArray() }).ToArray();
        return new(items, items.SelectMany(a => a.DependsOn.Select(dep => new ApplicationEdge(a.Code, dep))).ToArray());
    }
}
