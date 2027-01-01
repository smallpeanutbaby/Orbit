using Orbit.Domain.Common;

namespace Orbit.Domain.Configuration;

/// <summary>同一配置正在灰度的全部候选，按判断顺序排列。读取、监听和故障副本共用这一规则。</summary>
public sealed class CanarySet : IEquatable<CanarySet>
{
    /// <summary>一个配置同时生效的候选上限。</summary>
    public const int MaxActive = 10;

    /// <summary>没有灰度。</summary>
    public static readonly CanarySet Empty = new([]);

    private readonly Canary[] _items;

    private CanarySet(Canary[] items) => _items = items;

    /// <summary>优先级高的在前。优先级相同时，后提交的申请在前。</summary>
    public static CanarySet Of(IEnumerable<Canary> candidates)
    {
        Canary[] items = [.. candidates.OrderByDescending(item => item.Priority).ThenByDescending(item => item.Id)];
        return items.Length == 0 ? Empty : new(items);
    }

    /// <summary>客户端命中的第一个候选，都没有命中时返回空，应读取正式版。</summary>
    public Canary? Match(ConfigReader reader, long stableRevision) =>
        Array.Find(_items, item => item.Matches(reader, stableRevision));

    /// <summary>
    /// 批准新的候选之前检查数量和覆盖关系。两个范围相同的灰度只有一个会生效，另一个看似在灰度却没有客户端命中，因此直接拒绝。
    /// </summary>
    public void EnsureCanAdd(Canary next)
    {
        if (_items.Length >= MaxActive)
            throw new Fault(ErrorCode.ConfigCanaryActive, $"一个配置最多同时有 {MaxActive} 个灰度，请先结束其中一个。");
        var items = Of(_items.Append(next))._items;
        for (var i = 1; i < items.Length; i++)
        {
            if (items.Take(i).FirstOrDefault(items[i].IsCoveredBy) is not { } earlier) continue;
            throw new Fault(ErrorCode.ConfigCanaryActive, items[i].Id == next.Id
                ? $"灰度 #{earlier.Id} 会先命中这些客户端，此申请不会生效。请先结束 #{earlier.Id}，或调整比例、范围和优先级。"
                : $"批准后灰度 #{items[i].Id} 不再命中任何客户端。请先结束 #{items[i].Id}，或调整比例、范围和优先级。");
        }
    }

    /// <inheritdoc />
    public bool Equals(CanarySet? other) => other is not null && _items.AsSpan().SequenceEqual(other._items);

    /// <inheritdoc />
    public override bool Equals(object? obj) => Equals(obj as CanarySet);

    /// <inheritdoc />
    public override int GetHashCode() => _items.Aggregate(0, (hash, item) => HashCode.Combine(hash, item.Id));
}
