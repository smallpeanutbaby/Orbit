using System.Diagnostics;
using System.Security.Cryptography;
using Orbit.Application.Abstractions;
using Orbit.Application.Caching;
using Orbit.Application.Merging;
using Orbit.Application.Streaming;
using Orbit.Domain.Common;
using Orbit.Domain.Configuration;
using Orbit.Domain.Streaming;

namespace Orbit.Application.Configuration;

/// <summary>
/// 管理配置的当前值、变更记录和跨节点的内容监听。同时到达的读取共用一个事务，
/// 同一命名空间同时到达的发布和删除也共用一个事务，每次调用仍得到各自的结果。
/// </summary>
public sealed class ConfigurationCenter(IOrbitStore store, ChangeFeed feed, ReleasePolicy? policy = null, ReadCache? cache = null)
{
    /// <summary>一个事务最多写入的配置数，也是批量接口的上限。</summary>
    public const int BatchLimit = 100;

    // 正文最大 256 KiB，限制一批的数量以免一次占用过多内存。
    private const int ReadLimit = 100;

    // 同时执行的读取批数。再多只会让每批变小，数据库的开销随之增加。
    private const int ReadLanes = 2;

    private readonly MergedCalls<string, (ConfigKey Key, ConfigReader Reader, CacheTicket? Ticket), ConfigVersion> _reads =
        new((cluster, items, cancel) => store.Read(cluster, db => Load(db, items, cache), cancel), ReadLimit, ReadLanes, IsDamaged);

    private readonly MergedCalls<(string Cluster, string NamespaceId), ConfigWrite, ConfigVersion> _writes =
        new(async (target, writes, cancel) =>
        {
            var keys = ConfigWriter.Keys(writes);
            return await store.Write(target.Cluster, target.NamespaceId, db => ConfigWriter.Apply(db, writes, keys), cancel, new(Configs: keys));
        }, BatchLimit, separable: IsDamaged);

    // 正文被改动或缺少密钥时，只有这一项配置不能读取或改写。
    private static bool IsDamaged(Exception error) => error is InvalidDataException or CryptographicException or FormatException;

    /// <summary>未声明身份的读取只见稳定版。其他客户端与监听共用灰度规则和事务快照。</summary>
    /// <param name="scope">操作者和目标集群。</param>
    /// <param name="key">配置键。</param>
    /// <param name="cancel">随请求取消。</param>
    /// <param name="reader">客户端身份，用于匹配灰度。</param>
    /// <param name="keep">是否把结果留在内存中，供 <see cref="Recent"/> 使用。</param>
    public async Task<ConfigVersion> Get(UserScope scope, ConfigKey key, CancellationToken cancel, ConfigReader? reader = null, bool keep = false)
    {
        using var ticket = keep ? cache?.Begin(scope.ClusterId, key) : null;
        return (await _reads.Run(scope.ClusterId, (key, reader ?? ConfigReader.Anonymous, ticket), cancel))!;
    }

    /// <summary>返回内存中 1 秒内核对过的版本，没有时返回空。只用于声明可以接受的请求。</summary>
    public ConfigVersion? Recent(UserScope scope, ConfigKey key) => cache?.Config(scope.ClusterId, key);

    // 一次取得涉及的正式版和灰度，再逐项选择客户端应得到的版本。
    private static async Task<IReadOnlyList<Outcome<ConfigVersion>>> Load(IReadSession db,
        IReadOnlyList<(ConfigKey Key, ConfigReader Reader, CacheTicket? Ticket)> items, ReadCache? cache)
    {
        var stable = (await db.Configs([.. items.Select(item => item.Key).Distinct()])).ToDictionary(version => version.Identity());
        ConfigKey[] targeted = [.. items.Where(item => (!item.Reader.IsAnonymous || item.Ticket is not null) && stable.ContainsKey(item.Key))
            .Select(item => item.Key).Distinct()];
        var canaries = targeted.Length == 0 ? [] : (await db.Releases.Canaries(targeted))
            .GroupBy(canary => canary.Key).ToDictionary(group => group.Key, CanarySet.Of);
        var candidates = new Dictionary<long, ConfigRelease>();
        var results = new Outcome<ConfigVersion>[items.Count];
        var kept = new List<(CacheTicket, Action)>();
        for (var i = 0; i < items.Count; i++)
        {
            var (key, reader, ticket) = items[i];
            if (!stable.TryGetValue(key, out var version))
            {
                results[i] = new(null, new Fault(ErrorCode.ConfigNotFound, "配置不存在。"));
                continue;
            }
            // 灰度期间不同的客户端得到不同的版本，因此不放入内存。
            if (ticket is not null && !canaries.ContainsKey(key))
            {
                var current = version;
                kept.Add((ticket, () => cache!.Keep(ticket, current)));
            }
            if (canaries.GetValueOrDefault(key)?.Match(reader, version.Revision) is { } canary)
            {
                if (!candidates.TryGetValue(canary.Id, out var active))
                    candidates[canary.Id] = active = await db.Releases.Find(key.NamespaceId, canary.Id)
                        ?? throw new InvalidDataException("缺少生效中的申请。");
                version = active.Replace(version);
            }
            results[i] = new(version, null);
        }
        await ReadCache.Keep(db, kept);
        return results;
    }

    /// <summary>读取尚可恢复的正文，包括已经删除的配置的历史版本。</summary>
    public Task<List<ConfigVersion>> History(UserScope scope, ConfigKey key, CancellationToken cancel) =>
        store.Read(scope.ClusterId, db => db.History(key), cancel);

    /// <summary>直接写操作不能绕过审批策略或覆盖灰度基线。</summary>
    public Task<ConfigVersion?> Publish(UserScope scope, Change change, CancellationToken cancel)
    {
        policy?.EnsureDirectWrite();
        return _writes.Run((scope.ClusterId, change.Key.NamespaceId), new(scope.Actor, change, cancel), cancel);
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
            var result = await ConfigWriter.Apply(db, scope.Actor, change);
            await db.Audit(key.NamespaceId, "config.restore", $"{ConfigWriter.Target(key)}#{revision}", scope.Actor);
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
            var text = ConfigMetadata.CheckDescription(description);
            if (await ConfigWriter.Describe(db, key, text))
                await db.Audit(key.NamespaceId, "config.describe", ConfigWriter.Target(key), scope.Actor);
            return text;
        }, ct);

    private Task<int> Batch(UserScope scope, string ns, Change[] items, CancellationToken ct)
    {
        policy?.EnsureDirectWrite();
        if (items.Length is < 1 or > BatchLimit) throw Fault.Invalid($"每批需包含 1 至 {BatchLimit} 项。");
        if (items.Any(item => item.Key.NamespaceId != ns)) throw Fault.Invalid("一批配置须属于同一个命名空间。");
        if (items.DistinctBy(item => item.Key).Count() != items.Length) throw Fault.Invalid("本批配置键重复。");
        ConfigWrite[] writes = [.. items.Select(item => new ConfigWrite(scope.Actor, item))];
        var keys = ConfigWriter.Keys(writes);
        return store.Write(scope.ClusterId, ns, async db =>
        {
            var results = await ConfigWriter.Apply(db, writes, keys);
            // 抛出后整个事务回滚。
            foreach (var result in results) result.Get();
            return items.Length;
        }, ct, new(Configs: keys));
    }

    /// <summary>灰度以正式版为基线，正在灰度的键不能直接改写。在命名空间写锁内检查。</summary>
    internal static async Task EnsureStable(IWriteSession db, ConfigKey key)
    {
        if ((await db.Releases.Canaries([key])).Count > 0) throw ConfigWriter.CanaryActive();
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
