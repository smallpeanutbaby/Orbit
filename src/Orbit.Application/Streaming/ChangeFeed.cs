using Orbit.Application.Abstractions;
using Orbit.Application.Outage;
using Orbit.Domain.Streaming;

namespace Orbit.Application.Streaming;

/// <summary>SSE 和批量长轮询共用的变更来源。每个节点对每个被订阅的集群只运行一个读取循环。</summary>
public sealed class ChangeFeed
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, ClusterFeed> _feeds = [];
    private readonly IOrbitStore _store;
    private readonly OutageMirror? _mirror;

    /// <summary>循环在首次订阅时启动，没有订阅者时不访问数据库。</summary>
    /// <param name="store">数据库。</param>
    /// <param name="signals">本机提交后的通知。</param>
    /// <param name="live">数据库中断时改用内存登记，没有提供时订阅随数据库一起中断。</param>
    /// <param name="mirror">数据库中断期间供新订阅使用的配置副本。</param>
    public ChangeFeed(IOrbitStore store, StreamSignal signals, RegistryStore? live = null, OutageMirror? mirror = null)
    {
        (_store, _mirror) = (live ?? store, mirror);
        signals.Committed += Notify;
    }

    /// <summary>订阅一个或多个目标。视图中的状态都在本次调用之后读取。</summary>
    public StreamView Observe(string cluster, params IEnumerable<StreamTarget> targets)
    {
        StreamTarget[] wanted = [.. targets];
        if (wanted.Length == 0) throw new ArgumentException("至少需要一个订阅目标。", nameof(targets));
        lock (_gate)
        {
            if (_feeds.GetValueOrDefault(cluster)?.Attach(wanted) is { } view) return view;
            var feed = _feeds[cluster] = new(cluster, _store, _mirror);
            view = feed.Attach(wanted)!;
            // 共享任务不继承第一个 HTTP 请求的上下文和身份。
            using (ExecutionContext.SuppressFlow())
                _ = Task.Run(() => RunAsync(cluster, feed));
            return view;
        }
    }

    private async Task RunAsync(string cluster, ClusterFeed feed)
    {
        await feed.RunAsync();
        lock (_gate)
            if (_feeds.GetValueOrDefault(cluster) == feed) _feeds.Remove(cluster);
    }

    private void Notify(string cluster, string ns)
    {
        ClusterFeed? feed;
        lock (_gate) feed = _feeds.GetValueOrDefault(cluster);
        feed?.Notify(ns);
    }
}
