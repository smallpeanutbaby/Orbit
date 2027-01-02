using System.Diagnostics;
using Orbit.Application.Abstractions;
using Orbit.Domain.Streaming;

namespace Orbit.Application.Streaming;

/// <summary>一次长连接或长轮询持有一份目录租约，批量监听共用同一连接标识和生命周期。</summary>
public sealed record StreamLease(string Id, UserScope Scope, string NodeId, string Protocol, StreamClient Client,
    StreamTarget[] Targets)
{
    private long _savedAt;

    /// <summary>目录中的记录最近一次写入成功。</summary>
    public void Saved() => Interlocked.Exchange(ref _savedAt, Stopwatch.GetTimestamp());

    /// <summary>最近没有写入成功过，目录中没有记录是中断造成的，不是被其他操作移除。</summary>
    internal bool IsOverdue(TimeSpan limit) => Interlocked.Read(ref _savedAt) is var saved && (saved == 0 || Stopwatch.GetElapsedTime(saved) > limit);
}
