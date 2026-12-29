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
        store.Read(scope.ClusterId, async db => await db.Releases.Find(ns, id) ?? throw Fault.Missing("申请不存在。"), ct);

    /// <summary>提交仅保存候选，不改变稳定版或通知监听方。</summary>
    public Task<ConfigRelease> Submit(UserScope scope, Change change, int percentage, CancellationToken ct) =>
        store.Write(scope.ClusterId, change.Key.NamespaceId, async db =>
        {
            var proposal = ConfigRelease.Submit(change, await db.Config(change.Key), percentage, scope.Actor, db.Now);
            var stored = await db.ReleaseCommands.Add(proposal);
            await Audit(db, stored, "submit", scope.Actor);
            return stored;
        }, ct);

    /// <summary>在同一把写锁内重新读取状态与基线，过期的申请仍允许驳回或撤销。</summary>
    public Task<ConfigRelease> Decide(UserScope scope, string ns, long id, string action, CancellationToken ct) =>
        store.Write(scope.ClusterId, ns, async db =>
        {
            var existing = await db.Releases.Find(ns, id) ?? throw Fault.Missing("申请不存在。");
            var decided = existing.Decide(action, scope.Actor, db.Now);
            var change = decided.Change;
            if (action is "approve" or "promote")
            {
                if (action == "approve") await ConfigurationCenter.EnsureStable(db, change.Key);
                if (decided.Status == "published")
                    await ConfigurationCenter.Apply(db, scope.Actor, change);
                else if (!change.ShouldApply(await db.Config(change.Key)))
                    throw Fault.Conflict("配置没有变化。");
            }
            await db.ReleaseCommands.Update(decided);
            await Audit(db, decided, action, scope.Actor);
            return decided;
        }, ct);

    private static Task Audit(IWriteSession db, ConfigRelease release, string action, string actor)
    {
        var key = release.Change.Key;
        return db.Audit(key.NamespaceId, $"release.{action}", $"{key.Group}/{key.Name}#{release.Id}", actor);
    }
}
