using System.Diagnostics;
using Orbit.Application.Abstractions;
using Orbit.Application.Streaming;
using Orbit.Domain.Common;
using Orbit.Domain.Configuration;
using Orbit.Domain.Streaming;

namespace Orbit.Application.Configuration;

/// <summary>管理配置的当前值、变更记录和跨节点的内容监听。</summary>
public sealed class ConfigurationCenter(IOrbitStore store, ChangeFeed feed, ReleasePolicy? policy = null)
{
    /// <summary>未声明身份的读取只见稳定版。其他客户端与监听共用灰度规则和事务快照。</summary>
    public Task<ConfigVersion> Get(UserScope scope, ConfigKey key, CancellationToken cancel, ConfigReader? reader = null) =>
        store.Read(scope.ClusterId, async db =>
        {
            var stable = await db.Config(key) ?? throw new Fault(ErrorCode.ConfigNotFound, "配置不存在。");
            if (reader is null || reader.IsAnonymous) return stable;
            var canaries = CanarySet.Of(await db.Releases.Canaries([key]));
            if (canaries.Match(reader, stable.Revision) is not { } canary) return stable;
            var active = await db.Releases.Find(key.NamespaceId, canary.Id)
                ?? throw new InvalidDataException("缺少生效中的申请。");
            return active.Replace(stable);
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
                ?? throw new Fault(ErrorCode.ConfigRevisionNotFound, "历史版本不存在或已清理。");
            var change = new Change(key, selected.Format, selected.Content, expectedRevision);
            var result = await Apply(db, scope.Actor, change);
            await db.Audit(key.NamespaceId, "config.restore", $"{key.Group}/{key.Name}#{revision}", scope.Actor);
            return result ?? throw new InvalidDataException("恢复后配置不存在。");
        }, ct);
    }

    /// <summary>每批仅允许同一命名空间内不重复的配置，任一项失败则回滚整批及审计。</summary>
    public Task<int> Import(UserScope scope, string ns, Change[] items, CancellationToken ct) =>
        items.Any(item => item.Content is null)
            ? throw Fault.Invalid("批量导入不能删除配置。") : Batch(scope, ns, items, ct);

    /// <summary>一次删除多个配置，须指明每项的当前修订号。任一项已被修改或删除时整批不生效。</summary>
    public Task<int> Delete(UserScope scope, string ns, Change[] items, CancellationToken ct) =>
        items.Any(item => item.Content is not null || item.ExpectedRevision is not > 0)
            ? throw Fault.Invalid("批量删除的每一项都需要当前修订号。") : Batch(scope, ns, items, ct);

    /// <summary>
    /// 只修改说明，不产生新版本，也不通知监听方。开启强制审批时仍可直接修改，因为应用读到的内容不变。
    /// </summary>
    public Task<string> Describe(UserScope scope, ConfigKey key, string? description, CancellationToken ct) =>
        store.Write(scope.ClusterId, key.NamespaceId, async db =>
        {
            if (!(await db.Revisions([key])).ContainsKey(key)) throw new Fault(ErrorCode.ConfigNotFound, "配置不存在。");
            return await SaveDescription(db, scope.Actor, key, description);
        }, ct);

    private static async Task<string> SaveDescription(IWriteSession db, string actor, ConfigKey key, string? description)
    {
        var text = ConfigMetadata.CheckDescription(description);
        if (text == await db.ConfigDescription(key)) return text;
        await db.SaveConfigDescription(key, text);
        await db.Audit(key.NamespaceId, "config.describe", $"{key.Group}/{key.Name}", actor);
        return text;
    }

    private Task<int> Batch(UserScope scope, string ns, Change[] items, CancellationToken ct)
    {
        policy?.EnsureDirectWrite();
        if (items.Length is < 1 or > 100) throw Fault.Invalid("每批需包含 1 至 100 项。");
        if (items.Any(item => item.Key.NamespaceId != ns)) throw Fault.Invalid("一批配置须属于同一个命名空间。");
        var keys = items.Select(i => i.Key).Distinct().ToArray();
        if (keys.Length != items.Length) throw Fault.Invalid("本批配置键重复。");
        return store.Write(scope.ClusterId, ns, async db =>
        {
            if ((await db.Releases.Canaries(keys)).Count > 0) throw new Fault(ErrorCode.ConfigCanaryActive, "请先结束灰度发布。");
            foreach (var item in items) await Apply(db, scope.Actor, item);
            return items.Length;
        }, ct);
    }

    /// <summary>灰度以正式版为基线，正在灰度的键不能直接改写。在命名空间写锁内检查。</summary>
    internal static async Task EnsureStable(IWriteSession db, ConfigKey key)
    {
        if ((await db.Releases.Canaries([key])).Count > 0) throw new Fault(ErrorCode.ConfigCanaryActive, "请先结束灰度发布。");
    }

    /// <summary>调用方持有命名空间写锁。稳定版变更、审计与审核状态必须在同一事务中完成。</summary>
    internal static async Task<ConfigVersion?> Apply(IWriteSession db, string actor, Change change)
    {
        var current = await db.Config(change.Key);
        var applies = change.ShouldApply(current);
        if (change.Description is { } description) await SaveDescription(db, actor, change.Key, description);
        if (!applies) return current;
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

    /// <summary>先立即检查一次，再等待变化直到超时。只返回发生差异的监听项，正文需另行读取。</summary>
    public async Task<ConfigChanges> Listen(UserScope scope, Watch[] watches, int timeoutMs, CancellationToken cancel,
        ConfigReader? reader = null)
    {
        if (watches.Length is < 1 or > 256) throw Fault.Invalid("一次可监听 1 到 256 条配置。");
        if (watches.Any(w => w.Revision < 0)) throw Fault.Invalid("revision 不能为负。");
        if (timeoutMs is < 0 or > 30_000) throw Fault.Invalid("timeoutMs 必须在 0 到 30000 之间。");
        var start = Stopwatch.GetTimestamp();
        using var view = feed.Observe(scope.ClusterId, watches.Select(w => StreamTarget.Config(w.Key)));
        // 首次比较必须完成，不受较短的超时影响。等待期间所有监听者共用同一份读取结果。
        var updated = await view.WaitAsync(Timeout.InfiniteTimeSpan, cancel);
        while (updated)
        {
            // 多个请求项可引用同一键，按当前修订号去重返回。
            var changed = watches.Select(w => (Item: w, Revision: view[StreamTarget.Config(w.Key)].ForReader(reader ?? ConfigReader.Anonymous)))
                .Where(w => w.Revision != w.Item.Revision).Select(w => new Watch(w.Item.Key, w.Revision)).Distinct().ToArray();
            var left = TimeSpan.FromMilliseconds(timeoutMs) - Stopwatch.GetElapsedTime(start);
            var changedAt = view.TakeChangeTime();
            if (changed.Length != 0 || left <= TimeSpan.Zero) return new(changed, changedAt);
            updated = await view.WaitAsync(left, cancel);
        }
        return new([]);
    }
}
