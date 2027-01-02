using Orbit.Application.Abstractions;
using Orbit.Application.Clusters;
using Orbit.Application.Merging;
using Orbit.Domain.Auditing;
using Orbit.Domain.Common;
using Orbit.Domain.Naming;

namespace Orbit.Application.Naming;

/// <summary>
/// 临时实例可以保持一条长连接。进程崩溃时操作系统会断开连接，稍等片刻没有重新连上就移除实例，不必等到租约过期。
/// 机器断电或网络中断时没有断开信号，仍由租约处理。
/// </summary>
/// <param name="store">数据库。中断期间不能建立新的连接，也不提前移除实例。</param>
/// <param name="policy">断开后的等待时间。</param>
/// <param name="clock">计算等待时间的时钟。</param>
public sealed class InstanceConnections(IOrbitStore store, DisconnectPolicy policy, TimeProvider? clock = null)
{
    private const int BatchSize = 200;
    // 断开的连接较少时无法判断是不是网络的问题，按进程退出处理。
    private const int Many = 3;
    private const string Actor = "system:connection";
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Lock _gate = new();
    // 最近断开的时刻，只保留等待时间的两倍，用来判断是否同时断开。
    private readonly Queue<long> _lost = [];
    private int _open;

    private readonly MergedCalls<string, (InstanceKey Key, string Registration), string> _opening =
        new((cluster, items, cancel) => Attach(store, cluster, items, true, cancel), BatchSize);

    private readonly MergedCalls<(string Cluster, string NamespaceId), (InstanceConnection Connection, Func<TimeSpan> Age, bool Suspicious), DisconnectResult?> _closing =
        new((target, items, cancel) => Remove(store, target.Cluster, target.NamespaceId, items, cancel), BatchSize);

    /// <summary>本节点上正在保持的连接数。</summary>
    public int Count { get { lock (_gate) return _open; } }

    /// <summary>把实例与新的连接绑定，同时续约一次。实例之前的连接不再有效。</summary>
    /// <param name="scope">操作者和目标集群。</param>
    /// <param name="key">实例。</param>
    /// <param name="registration">注册时由服务端分配的代次，防止绑定到占用同一地址的其他进程。</param>
    /// <param name="cancel">随请求取消。</param>
    public async Task<InstanceConnection> Open(UserScope scope, InstanceKey key, string registration, CancellationToken cancel)
    {
        var id = await _opening.Run(scope.ClusterId, (key, registration), cancel)
            // 合并时没有找到的实例可能正被其他事务修改。单独等待并确认，不拖慢同一批的其他实例。
            ?? (await Attach(store, scope.ClusterId, [(key, registration)], false, cancel))[0].Get()
            ?? throw new Fault(ErrorCode.InstanceNotFound, "实例已过期或不存在，请重新注册。");
        lock (_gate) _open++;
        return new(scope.ClusterId, key, id);
    }

    private static Task<IReadOnlyList<Outcome<string>>> Attach(IOrbitStore store, string cluster,
        IReadOnlyList<(InstanceKey Key, string Registration)> items, bool free, CancellationToken cancel)
    {
        InstanceKey[] keys = [.. items.Select(item => item.Key).Distinct()];
        return store.Write<IReadOnlyList<Outcome<string>>>(cluster, null, async db =>
        {
            // 同一批共用一个标识，只需写入一次。标识只用来分辨同一实例的前后两次连接。
            var id = Guid.NewGuid().ToString("N");
            var hosts = (free ? await db.LockFreeInstances(keys) : await db.LockInstances(keys))
                .Select(host => host.At(db.Now, db.Lease)).OfType<Instance>().ToDictionary(host => host.Identity());
            var attached = new HashSet<InstanceKey>();
            var results = new Outcome<string>[items.Count];
            for (var i = 0; i < items.Count; i++)
            {
                var (key, registration) = items[i];
                if (!hosts.TryGetValue(key, out var host)) continue;
                if (!host.Ephemeral || host.Metadata.GetValueOrDefault(InstancePatch.RegistrationKey) != registration)
                {
                    results[i] = new(null, new Fault(ErrorCode.InstanceChanged, "该地址已重新注册，不能使用之前的代次。"));
                    continue;
                }
                attached.Add(key);
                results[i] = new(id, null);
            }
            await db.RenewInstances(attached, id);
            return results;
        }, cancel, free ? new(FreeInstances: keys) : new(Instances: keys));
    }

    /// <summary>连接正常结束，例如节点正在停止，或者已经请客户端改连其他节点。实例不受影响。</summary>
    public void Close()
    {
        lock (_gate) _open--;
    }

    /// <summary>连接意外断开。等待片刻，实例没有重新连接也没有续约时移除。</summary>
    public async Task<DisconnectResult> Lose(InstanceConnection connection)
    {
        var started = _clock.GetTimestamp();
        lock (_gate)
        {
            _open--;
            _lost.Enqueue(started);
        }
        if (policy.Grace <= TimeSpan.Zero) return DisconnectResult.Kept;
        await Task.Delay(policy.Grace, _clock);
        // 等待期间管理员可能停用了提前移除。
        if (policy.Grace <= TimeSpan.Zero) return DisconnectResult.Kept;
        return await _closing.Run((connection.Cluster, connection.Key.Service.NamespaceId),
            (connection, () => _clock.GetElapsedTime(started), Suspicious()), default) ?? DisconnectResult.Kept;
    }

    // 负载均衡重启或网络中断时，大量连接同时断开而进程仍在运行。此时移除实例会造成更大的故障。
    private bool Suspicious()
    {
        lock (_gate)
        {
            while (_lost.TryPeek(out var time) && _clock.GetElapsedTime(time) > policy.Grace * 2) _lost.Dequeue();
            return _lost.Count >= Many && _lost.Count > _open;
        }
    }

    private static Task<IReadOnlyList<Outcome<DisconnectResult?>>> Remove(IOrbitStore store, string cluster, string ns,
        IReadOnlyList<(InstanceConnection Connection, Func<TimeSpan> Age, bool Suspicious)> items, CancellationToken cancel)
    {
        InstanceKey[] keys = [.. items.Select(item => item.Connection.Key).Distinct()];
        return store.Write<IReadOnlyList<Outcome<DisconnectResult?>>>(cluster, ns, async db =>
        {
            var hosts = (await db.LockInstances(keys)).ToDictionary(host => host.Identity());
            var current = await db.InstanceConnections(keys);
            var removed = new HashSet<InstanceKey>();
            var results = new Outcome<DisconnectResult?>[items.Count];
            for (var i = 0; i < items.Count; i++)
            {
                var (connection, age, suspicious) = items[i];
                // 断开之后又有心跳，说明进程仍在运行，只是无法保持连接。两个时间都取自数据库，不受节点时钟影响。
                var lost = hosts.TryGetValue(connection.Key, out var host) && host.Ephemeral &&
                    current.GetValueOrDefault(connection.Key) == connection.Id &&
                    host.LastBeat <= db.Now - (long)age().TotalMilliseconds;
                if (lost && !suspicious) removed.Add(connection.Key);
                results[i] = new(!lost ? DisconnectResult.Kept : suspicious ? DisconnectResult.Suspicious : DisconnectResult.Removed, null);
            }
            await db.RemoveInstances(removed);
            await db.Audit(ns, [.. removed.Select(key => new AuditItem("instance.disconnect", Registry.Target(key), Actor))]);
            return results;
        }, cancel, new(Instances: keys));
    }
}
