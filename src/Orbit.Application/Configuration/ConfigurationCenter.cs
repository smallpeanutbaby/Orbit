using System.Diagnostics;

namespace Orbit.Application.Configuration;

public sealed record Watch(ConfigKey Key, string Digest);

public sealed class ConfigurationCenter(IOrbitStore store)
{
    public Task<ConfigVersion> Get(UserScope scope, ConfigKey key, CancellationToken cancel) =>
        store.Read(scope.ClusterId, async db => await db.Config(key)
            ?? throw Fault.Missing("配置不存在。"), cancel);

    public Task<List<ConfigVersion>> History(UserScope scope, ConfigKey key, CancellationToken cancel) =>
        store.Read(scope.ClusterId, db => db.History(key), cancel);

    public Task<bool> Publish(UserScope scope, Change change, CancellationToken cancel) =>
        store.Write(scope.ClusterId, change.Key.NamespaceId, async db =>
        {
            if (!change.ShouldApply(await db.Config(change.Key))) return false;
            await db.Append(change, 30);
            await db.Audit(change.Key.NamespaceId, change.Content is null ? "config.delete" : "config.publish",
                $"{change.Key.Group}/{change.Key.DataId}", scope.Actor);
            return true;
        }, cancel);

    // 每轮只读取被监听的摘要，等待期间不占用数据库连接。不同节点发布也能触发返回。
    public async Task<Watch[]> Listen(UserScope scope, Watch[] watches, int timeoutMs, CancellationToken cancel)
    {
        if (watches.Length is < 1 or > 256) throw Fault.Invalid("一次可监听 1 到 256 条配置。");
        var keys = watches.Select(w => w.Key).Distinct().ToArray();
        var start = Stopwatch.GetTimestamp();
        while (true)
        {
            var actual = await store.Read(scope.ClusterId, db => db.Digests(keys), cancel);
            var changed = watches.Where(w => !string.Equals(actual.GetValueOrDefault(w.Key, ""),
                w.Digest, StringComparison.OrdinalIgnoreCase)).ToArray();
            var left = timeoutMs - (int)Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (changed.Length != 0 || left <= 0) return changed;
            await Task.Delay(Math.Min(left, 400), cancel);
        }
    }
}
