using System.Diagnostics;
using Orbit.Application.Abstractions;
using Orbit.Domain.Streaming;

namespace Orbit.Application.Streaming;

/// <summary>一次长连接或长轮询持有一份目录租约，批量监听共用同一连接标识和生命周期。</summary>
public sealed record StreamLease(string Id, UserScope Scope, string NodeId, string Protocol, StreamClient Client,
    StreamTarget[] Targets)
{
    private const long Unknown = -1;
    private long _savedAt;
    private long _revision = Unknown;
    private long _savedRevision = Unknown;

    /// <summary>客户端在请求中说明的各配置修订号，只用于长轮询。</summary>
    public IReadOnlyDictionary<StreamTarget, long>? Held { get; init; }

    /// <summary>目录中的记录最近一次写入成功。</summary>
    public void Saved() => Interlocked.Exchange(ref _savedAt, Stopwatch.GetTimestamp());

    /// <summary>已经把这个修订号通知给只监听一个配置的连接，随下一次续约写入目录。</summary>
    public void Notified(long revision) => Interlocked.Exchange(ref _revision, revision);

    /// <summary>登记时写入的修订号，还没有通知过或不适用时为空。</summary>
    public long? RevisionOf(StreamTarget target) =>
        Held is not null ? Held.TryGetValue(target, out var held) ? held : null
            : Interlocked.Read(ref _revision) is var revision and not Unknown ? revision : null;

    /// <summary>上次写入目录之后又通知过的修订号，没有变化时为空。只由续约访问。</summary>
    internal long? Unreported => Interlocked.Read(ref _revision) is var revision && revision != _savedRevision ? revision : null;

    /// <summary>目录中已经是这个修订号。</summary>
    internal void Reported(long revision) => _savedRevision = revision;

    /// <summary>最近没有写入成功过，目录中没有记录是中断造成的，不是被其他操作移除。</summary>
    internal bool IsOverdue(TimeSpan limit) => Interlocked.Read(ref _savedAt) is var saved && (saved == 0 || Stopwatch.GetElapsedTime(saved) > limit);
}
