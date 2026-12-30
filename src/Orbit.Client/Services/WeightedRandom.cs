namespace Orbit.Client.Services;

/// <summary>按权重随机选择。请求量足够时，各项得到的流量与权重成正比。</summary>
public static class WeightedRandom
{
    /// <summary>从候选项中选择一项。</summary>
    /// <param name="items">候选项，不能为空。</param>
    /// <param name="weight">返回候选项的权重，须为有限正数。</param>
    public static T Pick<T>(IReadOnlyList<T> items, Func<T, double> weight)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(weight);
        if (items.Count == 0) throw new ArgumentException("候选项不能为空。", nameof(items));
        if (items.Count == 1) return items[0];
        var total = 0d;
        for (var i = 0; i < items.Count; i++) total += weight(items[i]);
        var point = Random.Shared.NextDouble() * total;
        for (var i = 0; i < items.Count - 1; i++)
        {
            point -= weight(items[i]);
            if (point < 0) return items[i];
        }
        return items[^1];
    }
}
