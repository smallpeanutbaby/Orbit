using Orbit.Application.Abstractions;
using Orbit.Domain.Common;
using Orbit.Domain.Configuration;

namespace Orbit.Application.Configuration;

/// <summary>管理配置空间用量与跨环境复制。克隆只从已确认的稳定版取值，沿用目标的审批与并发规则。</summary>
public sealed class ConfigManagement(IOrbitStore store, ReleasePolicy policy)
{
    /// <summary>未限额的空间按需计算用量，已限额的空间直接读取事务内维护的计数。</summary>
    public Task<ConfigQuota> Quota(UserScope scope, string ns, CancellationToken ct) =>
        store.Read(scope.ClusterId, db => db.MeasureQuota(ns), ct);

    /// <summary>启用、修改和解除配额与空间内发布使用同一把锁。</summary>
    public Task<ConfigQuota> SetQuota(UserScope scope, string ns, long maxKeys, long maxBytes, CancellationToken ct) =>
        store.Write(scope.ClusterId, ns, async db =>
        {
            var current = await db.MeasureQuota(ns);
            var next = (current with { MaxKeys = maxKeys, MaxBytes = maxBytes }).Check();
            await db.SaveQuota(next);
            await db.Audit(ns, "config.quota", $"keys={maxKeys},bytes={maxBytes}", scope.Actor);
            return next;
        }, ct);

    /// <summary>从只读快照提取指定版本，随后只锁定目标，避免两个空间互相克隆时产生反向锁序。</summary>
    public async Task<CloneResult> Clone(UserScope scope, ConfigKey source, long sourceRevision,
        ConfigKey target, long expectedRevision, CancellationToken ct)
    {
        if (source == target) throw Fault.Invalid("克隆目标不能与来源相同。");
        if (sourceRevision <= 0 || expectedRevision < 0) throw Fault.Invalid("请核对源和目标修订号。");
        var (snapshot, description) = await store.Read(scope.ClusterId, async db =>
            (await db.Config(source) ?? throw new Fault(ErrorCode.ConfigNotFound, "源配置不存在。"),
                await db.ConfigDescription(source)), ct);
        if (snapshot.Revision != sourceRevision) throw new Fault(ErrorCode.ConfigChanged, "源配置已变化，请刷新后再克隆。");
        var change = new Change(target, snapshot.Format, snapshot.Content, expectedRevision);
        return await store.Write(scope.ClusterId, target.NamespaceId, async db =>
        {
            await ConfigurationCenter.EnsureStable(db, target);
            CloneResult result;
            if (policy.RequireApproval)
            {
                var release = await ReleaseService.Propose(db, scope.Actor, change, 100);
                result = new(0, release.Id);
            }
            else
            {
                // 目标已经填写说明时保留，否则沿用源配置的说明。
                if (description.Length > 0 && await db.ConfigDescription(target) is "")
                    change = change with { Description = description };
                var saved = await ConfigurationCenter.Apply(db, scope.Actor, change)
                    ?? throw new InvalidDataException("未能读取克隆结果。");
                result = new(saved.Revision, 0);
            }
            await db.Audit(target.NamespaceId, "config.clone",
                $"{source.NamespaceId}/{source.Group}/{source.Name}#{sourceRevision} → {target.Group}/{target.Name}", scope.Actor);
            return result;
        }, ct);
    }
}
