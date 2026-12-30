using Orbit.Application.Abstractions;
using Orbit.Application.Naming;
using Orbit.Domain.Applications;
using Orbit.Domain.Common;
using Orbit.Domain.Identity;

namespace Orbit.Application.Applications;

/// <summary>管理应用生命周期和跨资源的只读视图。所有修改先锁定命名空间，避免并发认领服务或删除依赖目标。</summary>
public sealed class ApplicationCatalog(IOrbitStore store)
{
    /// <summary>按请求者资源权限生成应用目录和可见的拓扑。</summary>
    public Task<ApplicationGraph> List(UserScope scope, string ns, Permissions permissions, CancellationToken ct) =>
        store.Read(scope.ClusterId, async db =>
            ApplicationGraph.Visible(await db.Applications.List(ns), permissions), ct);

    /// <summary>按当前关联组合运行状态。仅有配置元数据权限时不查询对应的审批记录。</summary>
    public Task<ApplicationDetail> Detail(UserScope scope, string ns, string code, Permissions permissions, CancellationToken ct)
    {
        ManagedApplication.CheckCode(code);
        return store.Read(scope.ClusterId, async db =>
        {
            var queries = db.Applications;
            var graph = ApplicationGraph.Visible(await queries.List(ns), permissions);
            var app = graph.Items.SingleOrDefault(x => x.Code == code) ?? throw new Fault(ErrorCode.ApplicationNotFound, "未找到可见应用。");
            var hosts = Registry.Active(await queries.Instances(ns, app.Services), db)
                .OrderBy(h => h.GroupName, StringComparer.Ordinal).ThenBy(h => h.ServiceName, StringComparer.Ordinal)
                .ThenBy(h => h.Ip, StringComparer.Ordinal).ThenBy(h => h.Port).ToArray();
            var readable = app.Configs.Where(c => permissions.Allows(c.Address(ns))).ToArray();
            var dependents = graph.Edges.Where(e => e.Target == code).Select(e => e.Source).ToArray();
            return new ApplicationDetail(app, hosts, await queries.Configs(ns, app.Configs),
                await queries.Releases(ns, readable), dependents, await queries.Accounts(app.Accounts));
        }, ct);
    }

    /// <summary>创建时不传并发标记，替换时必须匹配旧标记。即使业务版本相同也生成新的标记。</summary>
    public Task<ManagedApplication> Save(UserScope scope, ManagedApplication draft, string? expectedState,
        CancellationToken ct)
    {
        draft.Validate();
        return store.Write(scope.ClusterId, draft.NamespaceId, async db =>
        {
            var apps = await db.Applications.List(draft.NamespaceId);
            var current = apps.SingleOrDefault(a => a.Code == draft.Code);
            if (current?.StateTag != expectedState)
                throw new Fault(ErrorCode.ApplicationChanged, "应用已存在、已更新或已删除，请刷新后再保存。");
            draft.CheckRelations(apps);
            if ((await db.Applications.Accounts(draft.Accounts)).Count != draft.Accounts.Count)
                throw Fault.Invalid("只允许绑定当前集群已有的服务账号。");

            var saved = draft with { StateTag = Guid.NewGuid().ToString("N"), UpdatedAt = db.Now };
            await db.ApplicationCommands.Save(saved);
            await db.Audit(saved.NamespaceId, current is null ? "application.create" : "application.update",
                saved.Code, scope.Actor);
            return saved;
        }, ct);
    }

    /// <summary>存在上游引用时拒绝删除。实例、配置和服务账号有独立生命周期，解除关联时不会改写它们。</summary>
    public Task<bool> Delete(UserScope scope, string ns, string code, string expectedState, CancellationToken ct)
    {
        ManagedApplication.CheckCode(code);
        return store.Write(scope.ClusterId, ns, async db =>
        {
            var apps = await db.Applications.List(ns);
            var current = apps.SingleOrDefault(x => x.Code == code) ?? throw new Fault(ErrorCode.ApplicationNotFound, "应用不存在。");
            if (current.StateTag != expectedState) throw new Fault(ErrorCode.ApplicationChanged, "应用已变更，请刷新后再删除。");
            if (apps.Any(a => a.DependsOn.Contains(code)))
                throw new Fault(ErrorCode.ApplicationInUse, "请先解除其他应用对此应用的依赖。");
            await db.ApplicationCommands.Delete(ns, code);
            await db.Audit(ns, "application.delete", code, scope.Actor);
            return true;
        }, ct);
    }
}
