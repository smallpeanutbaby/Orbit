using Orbit.Application.Abstractions;
using Orbit.Application.Merging;
using Orbit.Domain.Auditing;
using Orbit.Domain.Common;
using Orbit.Domain.Configuration;

namespace Orbit.Application.Configuration;

/// <summary>在写事务中应用配置变更。调用方持有命名空间写锁，正文、配额和审计在同一事务中提交。</summary>
internal static class ConfigWriter
{
    // 每个键保留最近 30 次变更，删除标记也占一个名额。
    private const int HistoryLimit = 30;

    /// <summary>应用一项变更，返回写入后的版本，删除时返回空。调用方负责检查灰度。</summary>
    internal static async Task<ConfigVersion?> Apply(IWriteSession db, string actor, Change change) =>
        (await Apply(db, [new(actor, change)], [change.Key], duringCanary: true))[0].Get();

    /// <summary>一批变更涉及的键，不含重复。</summary>
    internal static ConfigKey[] Keys(IReadOnlyList<ConfigWrite> writes) => [.. writes.Select(write => write.Change.Key).Distinct()];

    /// <summary>
    /// 按顺序应用同一命名空间的多项变更。先一次读取当前状态，逐项算出结果，再成批写入，数据库往返次数不随数量增长。
    /// 业务错误只影响所在的一项，由调用方决定是否让整个事务失败。
    /// </summary>
    /// <param name="db">写会话。</param>
    /// <param name="writes">依次应用的变更，后面的变更能看到前面的结果。</param>
    /// <param name="keys">由 <see cref="Keys"/> 得到的键。</param>
    /// <param name="duringCanary">是否允许改写正在灰度的配置，只用于灰度放量。</param>
    internal static async Task<Outcome<ConfigVersion>[]> Apply(IWriteSession db, IReadOnlyList<ConfigWrite> writes, ConfigKey[] keys,
        bool duringCanary = false)
    {
        var ns = writes[0].Change.Key.NamespaceId;
        var state = await db.ConfigState(ns, keys);
        var current = state.Versions.ToDictionary(version => version.Identity());
        var quota = state.Quota;
        var audit = new List<AuditItem>(writes.Count);
        var pending = new Dictionary<ConfigKey, (int Index, Change Change)>();
        var results = new Outcome<ConfigVersion>[writes.Count];
        for (var i = 0; i < writes.Count; i++)
        {
            var (actor, change, cancel) = writes[i];
            if (cancel.IsCancellationRequested) continue;
            // 每次变更都要有自己的修订号和历史记录，同一个键再次出现时先写入前面的变更。
            if (pending.ContainsKey(change.Key)) await Flush();
            var old = current.GetValueOrDefault(change.Key);
            try
            {
                if (!duringCanary && state.Canaries.Contains(change.Key)) throw CanaryActive();
                var applies = change.ShouldApply(old);
                var description = change.Description is { } text ? ConfigMetadata.CheckDescription(text) : null;
                // 配额检查失败时这一项不能留下任何痕迹，所以在它之后才开始写入。
                if (applies) quota = quota?.Replace(old?.Content, change.Content);
                if (description is not null && await Describe(db, change.Key, description))
                    audit.Add(new("config.describe", Target(change.Key), actor));
                if (applies)
                {
                    pending.Add(change.Key, (i, change));
                    audit.Add(new(change.Content is null ? "config.delete" : "config.publish", Target(change.Key), actor));
                }
                else results[i] = new(old, null);
            }
            catch (Fault fault) { results[i] = new(null, fault); }
        }
        await Flush();
        if (quota is not null && quota != state.Quota) await db.SaveQuota(quota);
        await db.Audit(ns, audit);
        return results;

        async Task Flush()
        {
            if (pending.Count == 0) return;
            var saved = (await db.Append([.. pending.Values.Select(item => item.Change)], HistoryLimit))
                .ToDictionary(version => version.Identity());
            foreach (var (key, (index, change)) in pending)
            {
                if (change.Content is null) current.Remove(key);
                else current[key] = saved[key];
                results[index] = new(current.GetValueOrDefault(key), null);
            }
            pending.Clear();
        }
    }

    /// <summary>保存说明，没有变化时返回 false。</summary>
    internal static async Task<bool> Describe(IWriteSession db, ConfigKey key, string text)
    {
        if (text == await db.ConfigDescription(key)) return false;
        await db.SaveConfigDescription(key, text);
        return true;
    }

    /// <summary>正在灰度的配置不能直接改写。</summary>
    internal static Fault CanaryActive() => new(ErrorCode.ConfigCanaryActive, "请先结束灰度发布。");

    /// <summary>便于阅读的审计目标。</summary>
    internal static string Target(ConfigKey key) => $"{key.Group}/{key.Name}";
}
