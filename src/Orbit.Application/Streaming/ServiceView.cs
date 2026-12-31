using System.Runtime.CompilerServices;
using Orbit.Domain.Naming;

namespace Orbit.Application.Streaming;

/// <summary>一次读取中符合某组筛选条件的实例。由条件相同的所有订阅者共用，内容不再改变。</summary>
public sealed class ServiceView
{
    // 用弱引用记住比较过的旧列表，避免新列表通过缓存把历次旧列表都留在内存中。
    private readonly ConditionalWeakTable<ServiceView, Lazy<ServiceChanges>> _changes = [];

    internal ServiceView((ServiceItem[] Items, bool Protected) result) => (Items, Protected) = result;

    /// <summary>按地址、端口和可用区排序的实例。</summary>
    public IReadOnlyList<ServiceItem> Items { get; }

    /// <summary>保护阈值是否已生效，此时列表包含不健康的实例。</summary>
    public bool Protected { get; }

    /// <summary>与之前推送过的列表比较。从同一份旧列表更新的订阅者得到同一个结果，只计算一次。</summary>
    public ServiceChanges ChangesSince(ServiceView previous) =>
        _changes.GetValue(previous, other => new(() => Compare(other))).Value;

    private ServiceChanges Compare(ServiceView previous)
    {
        var known = previous.Items.ToDictionary(item => item.Host.Identity());
        List<ServiceItem> updated = [];
        foreach (var item in Items)
            if (!known.Remove(item.Host.Identity(), out var before) || !before.Matches(item)) updated.Add(item);
        InstanceKey[] removed = [.. known.Keys];
        return new(updated, removed, Items.Count, Protected, Protected != previous.Protected);
    }
}
