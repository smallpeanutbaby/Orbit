using System.Diagnostics;
using Orbit.Application.Abstractions;
using Orbit.Application.Naming;
using Orbit.Domain.Configuration;
using Orbit.Domain.Naming;
using Orbit.Domain.Streaming;

namespace Orbit.Application.Streaming;

/// <summary>
/// 一个集群在本节点的变更读取循环。每轮用一次查询比较各命名空间的变更位置，只重新读取受影响的目标，
/// 因此没有变更时的数据库开销不随订阅者和目标的数量增长。
/// </summary>
internal sealed class ClusterFeed(string cluster, IOrbitStore store)
{
    // 其他节点的提交没有本机通知，由定时检查发现。
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(400);
    // 连续提交时合并读取，避免批量注册让循环不停查库。
    private static readonly TimeSpan Spacing = TimeSpan.FromMilliseconds(50);
    // 短暂故障不断开所有订阅者，持续失败时再让它们重连到其他节点。
    private static readonly TimeSpan Tolerance = TimeSpan.FromSeconds(2);
    // 各数据库对参数数量的限制不同，SQL Server 最多 2100 个。
    private const int BatchSize = 500;

    private readonly Lock _gate = new();
    private readonly Dictionary<StreamTarget, FeedTopic> _topics = [];
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private long _round;
    // 上一轮检查过的空间和见到的最大编号，只由循环访问。
    private HashSet<string> _checked = [];
    private long _seen;
    private bool _closed;

    /// <summary>加入订阅。循环已经结束时返回空，由调用方新建循环。</summary>
    internal StreamView? Attach(IEnumerable<StreamTarget> targets)
    {
        lock (_gate)
        {
            if (_closed) return null;
            var since = _round + 1;
            var topics = targets.Distinct().Select(target =>
            {
                if (!_topics.TryGetValue(target, out var topic)) _topics[target] = topic = new(target);
                topic.RequestedRound = since;
                return topic;
            }).ToArray();
            var view = new StreamView(this, topics, since);
            foreach (var topic in topics) topic.Views.Add(view);
            Wake();
            return view;
        }
    }

    internal void Detach(StreamView view)
    {
        lock (_gate)
        {
            foreach (var topic in view.Topics)
                if (topic.Views.Remove(view) && topic.Views.Count == 0) _topics.Remove(topic.Target);
            if (_topics.Count > 0 || _closed) return;
            _closed = true;
        }
        // 取消回调可能就地执行后续清理，不能在持锁时触发。
        _stop.Cancel();
    }

    internal int Observers(FeedTopic topic)
    {
        lock (_gate) return topic.Views.Count;
    }

    /// <summary>本机提交后立即开始下一轮，不必等待定时检查。</summary>
    internal void Notify(string ns)
    {
        lock (_gate)
            if (_topics.Keys.Any(target => target.NamespaceId == ns)) Wake();
    }

    private void Wake()
    {
        if (_wake.CurrentCount == 0) _wake.Release();
    }

    /// <summary>运行到最后一位订阅者离开，或数据库持续不可用。</summary>
    internal async Task RunAsync()
    {
        var ct = _stop.Token;
        long? failing = null;
        try
        {
            while (true)
            {
                var started = Stopwatch.GetTimestamp();
                try
                {
                    await ReadRoundAsync(ct);
                    failing = null;
                }
                catch (Exception) when (!ct.IsCancellationRequested &&
                                        Stopwatch.GetElapsedTime(failing ??= Stopwatch.GetTimestamp()) < Tolerance) { }
                await _wake.WaitAsync(Interval, ct);
                if (Spacing - Stopwatch.GetElapsedTime(started) is { Ticks: > 0 } rest) await Task.Delay(rest, ct);
            }
        }
        catch (Exception) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            lock (_gate)
            {
                _closed = true;
                foreach (var view in _topics.Values.SelectMany(topic => topic.Views)) view.Fail(ex);
            }
        }
    }

    private async Task ReadRoundAsync(CancellationToken ct)
    {
        FeedTopic[] topics;
        long round;
        lock (_gate)
        {
            round = ++_round;
            topics = [.. _topics.Values];
        }
        var namespaces = topics.Select(topic => topic.Target.NamespaceId).Distinct().ToArray();
        // 先取变更位置再读内容，两者分属不同事务。内容只会更新，最多多读一次，不会漏掉提交。
        // SQL Server 的读事务会持有锁，合在一起时可能与先写实例、后写审计的事务互相等待。
        var (now, clock, cursors, commits) = await store.Read(cluster, async db =>
        {
            // 数据库时间与本机单调时钟在同一时刻取值，之后用两者的差推算提交时刻，不受各节点系统时间影响。
            var clock = Stopwatch.GetTimestamp();
            var latest = await db.ChangeCursors(namespaces);
            // 刚开始订阅的空间没有等待推送的变更，不必读取它以前的记录。
            string[] fresh = [.. latest.Where(item => item.Value > _seen && _checked.Contains(item.Key)).Select(item => item.Key)];
            return (db.Now, clock, latest, fresh.Length == 0 ? [] : await db.FirstChanges(fresh, _seen));
        }, ct);
        _seen = cursors.Values.Append(_seen).Max();
        _checked = [.. namespaces];
        FeedTopic[] due;
        lock (_gate)
            due = [.. topics.Where(topic => topic.IsDue(cursors.GetValueOrDefault(topic.Target.NamespaceId), now))];
        if (due.Length == 0) return;

        var states = new Dictionary<StreamTarget, (StreamSnapshot Snapshot, long DueAt)>();
        var services = due.Where(topic => topic.Target.Kind == StreamTarget.ServiceKind).Select(topic => topic.Target).ToArray();
        var configs = due.Where(topic => topic.Target.Kind == StreamTarget.ConfigKind).Select(topic => topic.Target).ToArray();
        if (services.Length > 0) await store.Read(cluster, db => ReadServicesAsync(db, services, states), ct);
        if (configs.Length > 0) await store.Read(cluster, db => ReadConfigsAsync(db, configs, states), ct);

        lock (_gate)
        {
            var updated = new Dictionary<StreamView, long?>();
            foreach (var topic in due)
            {
                var (snapshot, dueAt) = states[topic.Target];
                var since = commits.TryGetValue(topic.Target.NamespaceId, out var commit) ? commit : topic.DueSince(now);
                var changed = topic.Update(snapshot, cursors.GetValueOrDefault(topic.Target.NamespaceId),
                    // 定期完整核对，覆盖直接修改数据库等不留审计的变更。时间错开，避免集中读取。
                    Math.Min(dueAt, now + Random.Shared.Next(20_000, 40_000)), round);
                long? changedAt = changed ? clock - (long)(Math.Max(0, now - since) / 1000d * Stopwatch.Frequency) : null;
                foreach (var view in topic.Views)
                    updated[view] = updated.GetValueOrDefault(view) is { } earlier && !(changedAt < earlier) ? earlier : changedAt;
            }
            // 全部目标更新后再通知，批量监听一次就能看到同一轮的全部变化。
            foreach (var (view, changedAt) in updated) view.Accept(round, changedAt);
        }
    }

    private static async Task<bool> ReadServicesAsync(IReadSession db, StreamTarget[] targets,
        Dictionary<StreamTarget, (StreamSnapshot, long)> states)
    {
        foreach (var scope in targets.GroupBy(target => (target.NamespaceId, target.Group)))
            foreach (var batch in scope.Chunk(BatchSize))
            {
                var hosts = await db.Hosts(scope.Key.NamespaceId, scope.Key.Group, [.. batch.Select(target => target.Name)]);
                var services = Registry.Active(hosts, db).ToLookup(host => host.ServiceName, StringComparer.Ordinal);
                var settings = await Registry.Settings(db, scope.Key.NamespaceId, scope.Key.Group,
                    [.. services.Where(Registry.NeedsSettings).Select(service => service.Key)]);
                foreach (var target in batch)
                {
                    // SDK 应用增量后按同样的规则排序，所有订阅者看到的顺序一致。
                    Instance[] active = [.. services[target.Name]
                        .OrderBy(host => host.Ip, StringComparer.Ordinal).ThenBy(host => host.Port)
                        .ThenBy(host => host.ClusterName, StringComparer.Ordinal)];
                    states[target] = (new(active, Settings: settings.GetValueOrDefault(target.Name)), FeedTopic.NextCheck(active, db.Lease, db.Now));
                }
            }
        return true;
    }

    private static async Task<bool> ReadConfigsAsync(IReadSession db, StreamTarget[] targets,
        Dictionary<StreamTarget, (StreamSnapshot, long)> states)
    {
        foreach (var batch in targets.Chunk(BatchSize))
        {
            ConfigKey[] keys = [.. batch.Select(target => new ConfigKey(target.NamespaceId, target.Group, target.Name))];
            var revisions = await db.Revisions(keys);
            var canaries = (await db.Releases.Canaries(keys)).ToDictionary(canary => canary.Key);
            foreach (var (target, key) in batch.Zip(keys))
                states[target] = (new([], revisions.GetValueOrDefault(key), canaries.GetValueOrDefault(key)), long.MaxValue);
        }
        return true;
    }
}
