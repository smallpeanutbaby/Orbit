namespace Orbit.Application.Operations;

/// <summary>一类订阅的推送情况。配置和服务分开统计，因为两者的内容大小和推送间隔差别很大。</summary>
public sealed class PushMetrics
{
    private long _connections;
    private long _sent;
    private long _failed;
    private long _bytes;

    /// <summary>从变更提交到写出推送的时间。其他节点提交的变更同样计入，由数据库时间推算。</summary>
    public DurationHistogram Latency { get; } = new();

    /// <summary>当前打开的推送连接和正在等待的长轮询。</summary>
    public long Connections => Interlocked.Read(ref _connections);

    /// <summary>已经写出的推送，包括建立连接后的第一份内容，不包括心跳。</summary>
    public long Sent => Interlocked.Read(ref _sent);

    /// <summary>没有写完就超时或断开的推送。客户端重连后会收到最新内容。</summary>
    public long Failed => Interlocked.Read(ref _failed);

    /// <summary>推送连接写出的字节数，不含心跳和长轮询。</summary>
    public long Bytes => Interlocked.Read(ref _bytes);

    /// <summary>登记一条连接。</summary>
    public void Open() => Interlocked.Increment(ref _connections);

    /// <summary>连接已经结束。</summary>
    public void Close() => Interlocked.Decrement(ref _connections);

    /// <summary>记录一次成功的推送。</summary>
    /// <param name="bytes">写出的字节数。</param>
    /// <param name="changedAt">变更提交时刻，使用单调时钟。连接后的第一份内容没有对应的变更，传空值。</param>
    public void Record(long bytes, long? changedAt)
    {
        Interlocked.Increment(ref _sent);
        Interlocked.Add(ref _bytes, bytes);
        if (changedAt is { } started) Latency.Record(started);
    }

    /// <summary>记录一次没有送达的推送。</summary>
    public void Fail() => Interlocked.Increment(ref _failed);
}
