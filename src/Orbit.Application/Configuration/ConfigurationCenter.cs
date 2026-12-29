using System.Diagnostics;
using Orbit.Application.Abstractions;
using Orbit.Domain.Common;
using Orbit.Domain.Configuration;

namespace Orbit.Application.Configuration;

/// <summary>管理配置的当前值、变更记录和跨节点的内容监听。</summary>
public sealed class ConfigurationCenter(IOrbitStore store)
{
    /// <summary>已删除的配置只保留历史，读取当前值时按缺失处理。</summary>
    public Task<ConfigVersion> Get(UserScope scope, ConfigKey key, CancellationToken cancel) =>
        store.Read(scope.ClusterId, async db => await db.Config(key)
            ?? throw Fault.Missing("配置不存在。"), cancel);

    /// <summary>读取尚可恢复的正文，包括已经删除的配置的历史版本。</summary>
    public Task<List<ConfigVersion>> History(UserScope scope, ConfigKey key, CancellationToken cancel) =>
        store.Read(scope.ClusterId, db => db.History(key), cancel);

    /// <summary>在命名空间写锁内校验版本并同时提交历史与审计，重复内容和类型不产生新记录。</summary>
    public Task<ConfigVersion?> Publish(UserScope scope, Change change, CancellationToken cancel) =>
        store.Write(scope.ClusterId, change.Key.NamespaceId, async db =>
        {
            var current = await db.Config(change.Key);
            if (!change.ShouldApply(current)) return current;
            // 每个键保留最近 30 次变更，删除标记也占一个名额。
            await db.Append(change, 30);
            await db.Audit(change.Key.NamespaceId, change.Content is null ? "config.delete" : "config.publish",
                $"{change.Key.Group}/{change.Key.Name}", scope.Actor);
            // 必须在锁内取得本次写入的版本。提交后再读取可能误把并发写入的版本返回给发布者。
            return change.Content is null ? null : await db.Config(change.Key)
                ?? throw new InvalidOperationException("发布后未能读取新版本。");
        }, cancel);

    /// <summary>先立即检查一次，再在超时预算内重复比较。只返回发生差异的监听项，正文需另行读取。</summary>
    public async Task<Watch[]> Listen(UserScope scope, Watch[] watches, int timeoutMs, CancellationToken cancel)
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
            var actual = await store.Read(scope.ClusterId, db => db.Revisions(keys), cancel);
            var changed = watches.Where(w => actual.GetValueOrDefault(w.Key) != w.Revision)
                .Select(w => new Watch(w.Key, actual.GetValueOrDefault(w.Key))).Distinct().ToArray();
            // 用单调计时器扣除查询耗时。数据库操作自身仍受数据库超时和取消令牌约束。
            var left = timeoutMs - (int)Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (changed.Length != 0 || left <= 0) return changed;
            await Task.Delay(Math.Min(left, 400), cancel);
        }
    }
}
