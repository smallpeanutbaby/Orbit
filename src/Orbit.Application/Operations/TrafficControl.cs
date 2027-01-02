using System.Collections.Concurrent;

namespace Orbit.Application.Operations;

/// <summary>按类别和来源 IP 限制单个节点的请求和长连接，避免突发流量或个别应用的错误用法拖垮整个节点。</summary>
public sealed class TrafficControl(TrafficLimits limits, TimeProvider? clock = null)
{
    // 一分钟没有请求的来源不再保留，避免来源很多时占用内存。
    private static readonly TimeSpan Idle = TimeSpan.FromMinutes(1);
    private const int MaxReported = 1000;
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly TokenBucket[] _buckets = [new(), new(), new()];
    private readonly ConcurrentDictionary<string, TokenBucket> _sources = new();
    private readonly long[] _observed = new long[Enum.GetValues<TrafficKind>().Length];
    private readonly long[] _rejected = new long[Enum.GetValues<TrafficKind>().Length];
    private readonly Lock _gate = new();
    private readonly Lock _recentGate = new();
    private readonly Dictionary<string, int> _connections = [];
    private Dictionary<(TrafficKind Kind, string Source), long> _recent = [];
    private int _open;
    private volatile TrafficLimits _limits = limits.Check();

    /// <summary>当前的上限，可以在运行中替换。</summary>
    public TrafficLimits Limits
    {
        get => _limits;
        set => _limits = value.Check();
    }

    /// <summary>正在保持的推送连接和长轮询数量。</summary>
    public int Open { get { lock (_gate) return _open; } }

    /// <summary>检查一次请求。返回空值表示放行，否则为建议等待的时间。</summary>
    public TimeSpan? Enter(TrafficKind kind, string source)
    {
        var current = _limits;
        if (current.Mode == TrafficMode.Off) return null;
        var now = _clock.GetUtcNow();
        // 先检查来源，单个来源超出的请求不占用所有应用共用的额度。
        if (current.RequestsPerIpPerSecond > 0 &&
            _sources.GetOrAdd(source, static _ => new()).Take(current.RequestsPerIpPerSecond, now) is var own && own > TimeSpan.Zero &&
            Exceeded(TrafficKind.IpRequests, source, current)) return own;
        var rate = kind switch
        {
            TrafficKind.Reads => current.ReadsPerSecond,
            TrafficKind.Registrations => current.RegistrationsPerSecond,
            TrafficKind.Management => current.ManagementPerSecond,
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        return rate > 0 && _buckets[(int)kind].Take(rate, now) is var wait && wait > TimeSpan.Zero &&
            Exceeded(kind, source, current) ? wait : null;
    }

    /// <summary>登记一条长连接。返回 false 表示应当拒绝，此时不需要调用 <see cref="Disconnect"/>。</summary>
    public bool Connect(string source)
    {
        lock (_gate)
        {
            // 没有启用限制时也要计数，之后启用时才知道已有多少连接。
            var (current, own) = (_limits, _connections.GetValueOrDefault(source));
            if (current.Mode != TrafficMode.Off &&
                (current.ConnectionsPerIp > 0 && own >= current.ConnectionsPerIp && Exceeded(TrafficKind.IpConnections, source, current) ||
                 current.Connections > 0 && _open >= current.Connections && Exceeded(TrafficKind.Connections, source, current)))
                return false;
            _open++;
            _connections[source] = own + 1;
            return true;
        }
    }

    /// <summary>长连接结束。</summary>
    public void Disconnect(string source)
    {
        lock (_gate)
        {
            _open--;
            if (_connections[source] == 1) _connections.Remove(source);
            else _connections[source]--;
        }
    }

    /// <summary>自启动以来超出上限的次数，分为只统计和已拒绝两种。</summary>
    public (long Observed, long Rejected) Total(TrafficKind kind) =>
        (Interlocked.Read(ref _observed[(int)kind]), Interlocked.Read(ref _rejected[(int)kind]));

    /// <summary>取出上次调用以来超出上限的次数和最主要的来源，同时清理不再活动的来源。没有超出时返回空值。</summary>
    public (long Count, TrafficKind Kind, string Source)? TakeRecent()
    {
        var expired = _clock.GetUtcNow() - Idle;
        foreach (var (source, bucket) in _sources)
            if (bucket.Used < expired) _sources.TryRemove(source, out _);
        Dictionary<(TrafficKind Kind, string Source), long> recent;
        lock (_recentGate) (recent, _recent) = (_recent, []);
        if (recent.Count == 0) return null;
        var most = recent.MaxBy(item => item.Value).Key;
        return (recent.Values.Sum(), most.Kind, most.Source);
    }

    // 返回是否需要拒绝。
    private bool Exceeded(TrafficKind kind, string source, TrafficLimits current)
    {
        var reject = current.Mode == TrafficMode.Enforce;
        Interlocked.Increment(ref (reject ? _rejected : _observed)[(int)kind]);
        lock (_recentGate)
        {
            var key = (kind, source);
            if (_recent.Count < MaxReported || _recent.ContainsKey(key)) _recent[key] = _recent.GetValueOrDefault(key) + 1;
        }
        return reject;
    }
}
