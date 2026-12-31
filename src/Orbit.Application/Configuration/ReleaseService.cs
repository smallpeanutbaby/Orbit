using Orbit.Domain.Identity;
using Orbit.Application.Abstractions;
using Orbit.Domain.Common;
using Orbit.Domain.Configuration;

namespace Orbit.Application.Configuration;

/// <summary>协调发布状态、稳定版变更和审计写入。提交与复核可由不同节点处理。</summary>
public sealed class ReleaseService(IOrbitStore store)
{
    /// <summary>每次读取最多一页申请，按编号倒序排列。</summary>
    public Task<List<ReleaseSummary>> List(UserScope scope, string ns, long? before, Permissions permissions, CancellationToken ct) =>
        store.Read(scope.ClusterId, db => db.Releases.List(ns, before, permissions), ct);

    /// <summary>从目标命名空间读取单个提案的原始内容。</summary>
    public Task<ConfigRelease> Get(UserScope scope, string ns, long id, CancellationToken ct) =>
        store.Read(scope.ClusterId, async db =>
            await db.Releases.Find(ns, id) ?? throw new Fault(ErrorCode.ReleaseNotFound, "申请不存在。"), ct);

    /// <summary>提交仅保存候选，不改变稳定版或通知监听方。</summary>
    public Task<ConfigRelease> Submit(UserScope scope, Change change, int? percentage, CanaryTargets? targets, CancellationToken ct,
        int? priority = null) =>
        store.Write(scope.ClusterId, change.Key.NamespaceId, db => Propose(db, scope.Actor, change, percentage, targets, priority), ct);

    /// <summary>普通提交与克隆共享申请路径。提交时预检配额，不预留容量，放量时再检查。</summary>
    internal static async Task<ConfigRelease> Propose(IWriteSession db, string actor, Change change, int? percentage,
        CanaryTargets? targets = null, int? priority = null)
    {
        var current = await db.Config(change.Key);
        var proposal = ConfigRelease.Submit(change, current, percentage, actor, db.Now, targets, priority);
        (await db.Quota(change.Key.NamespaceId))?.Replace(current?.Content, change.Content);
        var stored = await db.ReleaseCommands.Add(proposal);
        await Audit(db, stored, "submit", actor);
        return stored;
    }

    /// <summary>在同一把写锁内重新读取状态与基线，过期的申请仍允许驳回或撤销。</summary>
    public Task<ConfigRelease> Decide(UserScope scope, string ns, long id, string action, CancellationToken ct) =>
        store.Write(scope.ClusterId, ns, async db =>
        {
            var existing = await db.Releases.Find(ns, id) ?? throw new Fault(ErrorCode.ReleaseNotFound, "申请不存在。");
            var decided = existing.Decide(action, scope.Actor, db.Now);
            var change = decided.Change;
            if (action is "approve" or "promote")
            {
                if (decided.Status == "published")
                {
                    if (action == "approve") await ConfigurationCenter.EnsureStable(db, change.Key);
                    else await EndOthers(db, decided, scope.Actor);
                    await ConfigurationCenter.Apply(db, scope.Actor, change);
                }
                else
                {
                    CanarySet.Of(await db.Releases.Canaries([change.Key])).EnsureCanAdd(decided.ToCanary());
                    var current = await db.Config(change.Key);
                    if (!change.ShouldApply(current)) throw new Fault(ErrorCode.ConfigUnchanged, "配置没有变化。");
                    (await db.Quota(ns))?.Replace(current?.Content, change.Content);
                }
            }
            await db.ReleaseCommands.Update(decided);
            await Audit(db, decided, action, scope.Actor);
            return decided;
        }, ct);

    // 放量后正式版改变，其他候选的基线随之过期。留在灰度状态只会阻挡后续发布。
    private static async Task EndOthers(IWriteSession db, ConfigRelease promoted, string actor)
    {
        var key = promoted.Change.Key;
        foreach (var canary in await db.Releases.Canaries([key]))
        {
            if (canary.Id == promoted.Id || await db.Releases.Find(key.NamespaceId, canary.Id) is not { } other) continue;
            var ended = other.End(db.Now);
            await db.ReleaseCommands.Update(ended);
            await Audit(db, ended, "cancel", actor);
        }
    }

    private static Task Audit(IWriteSession db, ConfigRelease release, string action, string actor)
    {
        var key = release.Change.Key;
        return db.Audit(key.NamespaceId, $"release.{action}", $"{key.Group}/{key.Name}#{release.Id}", actor);
    }
}
