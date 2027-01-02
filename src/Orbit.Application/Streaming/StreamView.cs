using System.Runtime.ExceptionServices;
using Orbit.Domain.Streaming;

namespace Orbit.Application.Streaming;

/// <summary>一位订阅者对一个或多个目标的视图。只保留最新状态，处理较慢时中间变化会合并。用完须释放。</summary>
public sealed class StreamView : IDisposable
{
    private readonly ClusterFeed _feed;
    private readonly Dictionary<StreamTarget, FeedTopic> _topics;
    // 循环在自己的锁内发出信号，计数不会超过一。
    private readonly SemaphoreSlim _signal = new(0, 1);
    private volatile Exception? _failure;
    private bool _started;
    private long _changedAt = long.MaxValue;

    internal StreamView(ClusterFeed feed, IEnumerable<FeedTopic> topics, long since)
    {
        _feed = feed;
        _topics = topics.ToDictionary(topic => topic.Target);
        Since = since;
    }

    /// <summary>从此轮次开始的读取才晚于订阅时刻。</summary>
    internal long Since { get; }

    /// <summary>已经交付过内容。只由循环在锁内访问。</summary>
    internal bool IsStarted => _started;

    internal IEnumerable<FeedTopic> Topics => _topics.Values;

    /// <summary>等待新的状态，首次等待会在全部目标都读取后返回。超时返回 false，读取循环失败时抛出原因。</summary>
    public async Task<bool> WaitAsync(TimeSpan timeout, CancellationToken ct)
    {
        var signaled = await _signal.WaitAsync(timeout, ct);
        if (_failure is { } failure) ExceptionDispatchInfo.Throw(failure);
        return signaled;
    }

    /// <summary>读取目标的最新状态，须在首次等待成功后调用。</summary>
    public StreamSnapshot this[StreamTarget target] => _topics[target].Current;

    /// <summary>
    /// 取出尚未处理的变化中最早一次的提交时刻，使用单调时钟，取出后清空。
    /// 首次读取的内容不是变化，返回空。处理期间合并的多次变化从第一次算起。
    /// </summary>
    public long? TakeChangeTime() =>
        Interlocked.Exchange(ref _changedAt, long.MaxValue) is var time and < long.MaxValue ? time : null;

    /// <summary>本节点上订阅同一目标的人数，包括自己。</summary>
    public int Observers(StreamTarget target) => _feed.Observers(_topics[target]);

    /// <summary>取消订阅。最后一位订阅者离开后停止读取数据库。</summary>
    public void Dispose() => _feed.Detach(this);

    // 以下方法由循环在锁内调用。
    internal void Accept(long round, long? changedAt)
    {
        if (round < Since || changedAt is null && _started) return;
        // 写入只发生在循环的锁内，取出方可能同时清空。清空后写入的仍是本次变化的时刻。
        if (_started && changedAt < Interlocked.Read(ref _changedAt)) Interlocked.Exchange(ref _changedAt, changedAt.Value);
        _started = true;
        Signal();
    }

    internal void Fail(Exception failure)
    {
        _failure = failure;
        Signal();
    }

    private void Signal()
    {
        if (_signal.CurrentCount == 0) _signal.Release();
    }
}
