using System.Diagnostics;
using Orbit.Application.Abstractions;
using Orbit.Domain.Common;
using Orbit.Domain.Configuration;

namespace Orbit.Application.Configuration;

/// <summary>管理配置的当前值、变更记录和跨节点的内容监听。</summary>
public sealed class ConfigurationCenter(IOrbitStore store, ReleasePolicy? policy = null)
{
    /// <summary>普通读取只见稳定版。指定客户端时，与监听共用灰度分桶规则和事务快照。</summary>
    public Task<ConfigVersion> Get(UserScope scope, ConfigKey key, CancellationToken cancel, string? clientId = null) =>
        store.Read(scope.ClusterId, async db =>
        {
            var stable = await db.Config(key) ?? throw Fault.Missing("配置不存在。");
            if (clientId is null) return stable;
            var canary = (await db.Releases.Canaries([key])).SingleOrDefault();
            if (canary is null || !canary.Matches(clientId, stable.Revision)) return stable;
            var active = await db.Releases.Find(key.NamespaceId, canary.Id)
                ?? throw new InvalidDataException("缺少生效中的申请。");
            return stable with
            {
                Format = active.Change.Format,
                Content = active.Change.Content ?? throw new InvalidDataException("灰度申请缺少正文。"),
                Revision = canary.Revision,
                ModifiedAt = active.UpdatedAt
            };
        }, cancel);

    /// <summary>读取尚可恢复的正文，包括已经删除的配置的历史版本。</summary>
    public Task<List<ConfigVersion>> History(UserScope scope, ConfigKey key, CancellationToken cancel) =>
        store.Read(scope.ClusterId, db => db.History(key), cancel);

    /// <summary>直接写操作不能绕过审批策略或覆盖灰度基线。</summary>
    public Task<ConfigVersion?> Publish(UserScope scope, Change change, CancellationToken cancel)
    {
        policy?.EnsureDirectWrite();
        return store.Write(scope.ClusterId, change.Key.NamespaceId, async db =>
        {
            await EnsureStable(db, change.Key);
            return await Apply(db, scope.Actor, change);
        }, cancel);
    }

    /// <summary>返回当前配置或已删除键的元数据，不解密正文。</summary>
    public Task<ConfigPage> Search(UserScope scope, ConfigFilter filter, CancellationToken ct) =>
        store.Read(scope.ClusterId, db => db.FindConfigs(filter), ct);

    /// <summary>按可读权限导出稳定版，元数据权限不能读取正文。</summary>
    public Task<ExportPage> Export(UserScope scope, ConfigFilter filter, CancellationToken ct) =>
        store.Read(scope.ClusterId, db => db.ExportConfigs(filter), ct);

    /// <summary>从锁内读取的历史版本复制正文，按照期望的当前修订号重新发布，不删除现有历史。</summary>
    public Task<ConfigVersion> Restore(UserScope scope, ConfigKey key, long revision, long expectedRevision,
        CancellationToken ct)
    {
        policy?.EnsureDirectWrite();
        if (revision <= 0) throw Fault.Invalid("请选择正整数历史修订号。");
        return store.Write(scope.ClusterId, key.NamespaceId, async db =>
        {
            await EnsureStable(db, key);
            var selected = (await db.History(key)).SingleOrDefault(v => v.Revision == revision)
                ?? throw Fault.Missing("历史版本不存在或已清理。");
            var change = new Change(key, selected.Format, selected.Content, expectedRevision);
            var result = await Apply(db, scope.Actor, change);
            await db.Audit(key.NamespaceId, "config.restore", $"{key.Group}/{key.Name}#{revision}", scope.Actor);
            return result ?? throw new InvalidDataException("恢复后配置不存在。");
        }, ct);
    }

    /// <summary>每批仅允许同一命名空间内不重复的配置，任一项失败则回滚整批及审计。</summary>
    public Task<int> Import(UserScope scope, string ns, Change[] items, CancellationToken ct)
    {
        policy?.EnsureDirectWrite();
        if (items.Length is < 1 or > 100) throw Fault.Invalid("每批需包含 1 至 100 项。");
        if (items.Any(item => item.Key.NamespaceId != ns || item.Content is null))
            throw Fault.Invalid("批量导入不能跨命名空间或删除配置。");
        var keys = items.Select(i => i.Key).Distinct().ToArray();
        if (keys.Length != items.Length) throw Fault.Invalid("本批配置键重复。");
        return store.Write(scope.ClusterId, ns, async db =>
        {
            if ((await db.Releases.Canaries(keys)).Count > 0) throw Fault.Conflict("请先结束灰度发布。");
            foreach (var item in items) await Apply(db, scope.Actor, item);
            return items.Length;
        }, ct);
    }

    /// <summary>同一键最多有一项生效中的灰度申请，在命名空间写锁内检查。</summary>
    internal static async Task EnsureStable(IWriteSession db, ConfigKey key)
    {
        if ((await db.Releases.Canaries([key])).Count > 0) throw Fault.Conflict("请先结束灰度发布。");
    }

    /// <summary>调用方持有命名空间写锁。稳定版变更、审计与审核状态必须在同一事务中完成。</summary>
    internal static async Task<ConfigVersion?> Apply(IWriteSession db, string actor, Change change)
    {
        var current = await db.Config(change.Key);
        if (!change.ShouldApply(current)) return current;
        if (await db.Quota(change.Key.NamespaceId) is { } quota)
            await db.SaveQuota(quota.Replace(current?.Content, change.Content));
        // 每个键保留最近 30 次变更，删除标记也占一个名额。
        await db.Append(change, 30);
        await db.Audit(change.Key.NamespaceId, change.Content is null ? "config.delete" : "config.publish",
            $"{change.Key.Group}/{change.Key.Name}", actor);
        // 在事务内读回，避免并发发布者的下一次写入影响本次返回值。
        return change.Content is null ? null : await db.Config(change.Key)
            ?? throw new InvalidOperationException("发布后未能读取新版本。");
    }

    /// <summary>先立即检查一次，再在超时预算内重复比较。只返回发生差异的监听项，正文需另行读取。</summary>
    public async Task<Watch[]> Listen(UserScope scope, Watch[] watches, int timeoutMs, CancellationToken cancel,
        string? clientId = null)
    {
        if (watches.Length is < 1 or > 256) throw Fault.Invalid("一次可监听 1 到 256 条配置。");
        if (watches.Any(w => w.Revision < 0)) throw Fault.Invalid("revision 不能为负。");
        if (timeoutMs is < 0 or > 30_000) throw Fault.Invalid("timeoutMs 必须在 0 到 30000 之间。");
        // 多个请求项可引用同一键。批量查一次后按当前修订号去重返回。
        var keys = watches.Select(w => w.Key).Distinct().ToArray();
        var start = Stopwatch.GetTimestamp();
        while (true)
        {
            // 每轮读取后立即释放连接，下次迭代能看到其他节点刚提交的变更。
            var actual = await store.Read(scope.ClusterId, async db =>
            {
                var revisions = await db.Revisions(keys);
                if (clientId is not null)
                    foreach (var candidate in await db.Releases.Canaries(keys))
                        if (candidate.Matches(clientId, revisions.GetValueOrDefault(candidate.Key)))
                            revisions[candidate.Key] = candidate.Revision;
                return revisions;
            }, cancel);
            var changed = watches.Where(w => actual.GetValueOrDefault(w.Key) != w.Revision)
                .Select(w => new Watch(w.Key, actual.GetValueOrDefault(w.Key))).Distinct().ToArray();
            // 用单调计时器扣除查询耗时。数据库操作自身仍受数据库超时和取消令牌约束。
            var left = timeoutMs - (int)Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (changed.Length != 0 || left <= 0) return changed;
            await Task.Delay(Math.Min(left, 400), cancel);
        }
    }
}
