using System.Collections.Concurrent;
using System.Net;

namespace Orbit.Client.Services;

/// <summary>记录刚发生连接故障的实例，在冷却时间内优先选择其他实例。只影响当前进程，可由所有请求共用。</summary>
/// <param name="duration">每次报告故障后避开该实例的时长。</param>
public sealed class EndpointCooldown(TimeSpan duration)
{
    private readonly long _durationMs = (long)duration.TotalMilliseconds;
    private readonly ConcurrentDictionary<IPEndPoint, long> _failed = new();

    /// <summary>报告一次连接失败，重新开始计时。</summary>
    public void Report(IPEndPoint address) => _failed[address] = Environment.TickCount64 + _durationMs;

    /// <summary>去掉冷却中的实例。全部实例都在冷却时返回原列表，避免一次网络抖动让服务彻底不可用。</summary>
    /// <param name="items">当前可用的实例。</param>
    /// <param name="address">取得实例的地址。</param>
    public IReadOnlyList<T> Prefer<T>(IReadOnlyList<T> items, Func<T, IPEndPoint> address)
    {
        if (_failed.IsEmpty) return items;
        var now = Environment.TickCount64;
        var working = items.Where(item => !_failed.TryGetValue(address(item), out var until) || until <= now).ToArray();
        return working.Length > 0 ? working : items;
    }

    /// <summary>实例列表更新后，清除已不在列表中的记录。</summary>
    public void Retain(IEnumerable<IPEndPoint> current)
    {
        if (_failed.IsEmpty) return;
        var known = current.ToHashSet();
        foreach (var address in _failed.Keys.Where(address => !known.Contains(address))) _failed.TryRemove(address, out _);
    }
}
