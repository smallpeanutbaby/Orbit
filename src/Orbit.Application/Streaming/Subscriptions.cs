using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Orbit.Application.Abstractions;
using Orbit.Application.Clusters;
using Orbit.Application.Naming;
using Orbit.Domain.Configuration;
using Orbit.Domain.Streaming;

namespace Orbit.Application.Streaming;

/// <summary>每个节点对同一集群、同一目标只启动一个读取循环。慢连接只保留最后一份完整状态。</summary>
public sealed class Subscriptions(IOrbitStore store, IStreamStore directory, StreamSignal signals, Deployment server)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<(string Cluster, StreamTarget Target), Topic> _topics = [];

    // 读者可独立取消。最后一个读者退出才停止共享查询，避免一次断开影响同一服务的其他调用者。
    private sealed class Topic
    {
        internal readonly Channel<bool> Wake = Channel.CreateBounded<bool>(1);
        internal readonly HashSet<ChannelWriter<StreamSnapshot>> Readers = [];
        internal readonly CancellationTokenSource Stop = new();
    }

    /// <summary>为 SSE 或批量长轮询登记临时租约。重复的查询项只计一次。</summary>
    public async Task<StreamLease> Open(UserScope scope, StreamClient client, string protocol,
        IEnumerable<StreamTarget> targets, CancellationToken ct)
    {
        var lease = new StreamLease(Guid.NewGuid().ToString("N"), scope, server.NodeId, protocol, client,
            targets.Distinct().ToArray());
        await directory.Register(lease, ct);
        return lease;
    }

    /// <summary>活动连接的周期性续约仅影响本连接。</summary>
    public Task<bool> Renew(StreamLease lease, CancellationToken ct) => directory.Renew(lease, ct);

    /// <summary>正常结束后主动释放目录记录，进程崩溃则由超时清理。</summary>
    public Task Close(StreamLease lease, CancellationToken ct) => directory.Remove(lease, ct);

    /// <summary>管理端查询活动连接，跨节点合并由目录负责。</summary>
    public Task<SubscriptionPage> List(UserScope scope, SubscriptionFilter filter, CancellationToken ct) =>
        directory.List(scope.ClusterId, filter, ct);

    /// <summary>先读首帧，再根据本地提交信号和跨节点复查刷新。等待期间不占用数据库连接。</summary>
    public async IAsyncEnumerable<StreamSnapshot> Observe(string cluster, StreamTarget target,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var pipe = Channel.CreateBounded<StreamSnapshot>(new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, SingleWriter = true
        });
        var key = (cluster, target);
        Topic topic;
        lock (_gate)
        {
            if (!_topics.TryGetValue(key, out var active))
            {
                _topics[key] = topic = new();
                signals.Add(cluster, target.NamespaceId, topic.Wake.Writer);
                // 共享任务不继承第一个 HTTP 请求的上下文和身份。
                using (ExecutionContext.SuppressFlow())
                    _ = Task.Run(() => ObserveTopic(cluster, target, topic));
            }
            else
            {
                topic = active;
                topic.Wake.Writer.TryWrite(true);
            }
            topic.Readers.Add(pipe.Writer);
        }
        try
        {
            await foreach (var state in pipe.Reader.ReadAllAsync(ct)) yield return state;
        }
        finally
        {
            lock (_gate)
            {
                topic.Readers.Remove(pipe.Writer);
                if (topic.Readers.Count == 0 && _topics.GetValueOrDefault(key) == topic)
                {
                    _topics.Remove(key);
                    topic.Stop.Cancel();
                }
            }
        }
    }

    private async Task ObserveTopic(string cluster, StreamTarget target, Topic topic)
    {
        var ct = topic.Stop.Token;
        Exception? failure = null;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var snapshot = await Read(cluster, target, ct);
                lock (_gate)
                    foreach (var writer in topic.Readers) writer.TryWrite(snapshot);
                // 跨节点提交与租约到期不一定有本地事件，因此每秒核对一次。
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
                wait.CancelAfter(TimeSpan.FromSeconds(1));
                try { await topic.Wake.Reader.ReadAsync(wait.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { failure = ex; }
        finally
        {
            signals.Remove(cluster, target.NamespaceId, topic.Wake.Writer);
            lock (_gate)
            {
                if (_topics.GetValueOrDefault((cluster, target)) == topic) _topics.Remove((cluster, target));
                foreach (var writer in topic.Readers) writer.TryComplete(failure);
                topic.Stop.Dispose();
            }
        }
    }

    private Task<StreamSnapshot> Read(string cluster, StreamTarget target, CancellationToken ct) =>
        store.Read<StreamSnapshot>(cluster, async db =>
        {
            var ns = target.NamespaceId;
            if (target.Kind == "service")
            {
                var hosts = await db.Hosts(ns, new(ns, target.Group, target.Name));
                return new(Registry.Active(hosts, db).OrderBy(h => h.Ip).ThenBy(h => h.Port)
                    .ThenBy(h => h.ClusterName, StringComparer.Ordinal).ToArray());
            }
            var key = new ConfigKey(ns, target.Group, target.Name);
            var revision = (await db.Revisions([key])).GetValueOrDefault(key);
            var canary = (await db.Releases.Canaries([key])).SingleOrDefault();
            return new([], revision, canary);
        }, ct);
}
