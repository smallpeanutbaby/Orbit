using Orbit.Application.Streaming;
using Orbit.Domain.Naming;

namespace Orbit.UnitTests.Application.Streaming;

/// <summary>验证订阅者共用筛选结果，以及两份列表之间的差异。</summary>
public sealed class ServiceViewTests
{
    private static readonly InstanceFilter All = new([], false);
    private static readonly InstanceFilter Available = new([], true);

    private static Instance Host(int number, string zone = "east") => new("dev", "shop", "orders", zone, $"10.0.0.{number}", 80,
        1, true, true, true, [], 1000);

    /// <summary>条件相同时只筛选一次。可用区的顺序和重复项不影响结果。</summary>
    [Fact]
    public void SharesTheListBetweenEqualFilters()
    {
        var snapshot = new StreamSnapshot([Host(1), Host(2, "west"), Host(3) with { Enabled = false }]);

        var east = snapshot.View(new(["east", "north"], true));
        Assert.Same(east, snapshot.View(new(["north", "east", "north"], true)));
        Assert.Equal("10.0.0.1", Assert.Single(east.Items).Host.Ip);
        Assert.Equal(2, snapshot.View(new(["east", "north"], false)).Items.Count);
        Assert.Equal(2, snapshot.View(Available).Items.Count);
        Assert.Equal(3, snapshot.View(All).Items.Count);
    }

    /// <summary>只报告新增、修改和消失的实例。失联实例对只看可用实例的订阅者而言已经消失。</summary>
    [Fact]
    public void ReportsOnlyVisibleChanges()
    {
        var before = new StreamSnapshot([Host(1), Host(2), Host(3), Host(4)]);
        var after = new StreamSnapshot([Host(1) with { LastBeat = 9000 }, Host(2) with { Weight = 5 }, Host(3) with { Healthy = false }, Host(5)]);

        var changes = after.View(All).ChangesSince(before.View(All));
        Assert.Equal(["10.0.0.2", "10.0.0.3", "10.0.0.5"], changes.Updated.Select(item => item.Host.Ip));
        Assert.Equal("10.0.0.4", Assert.Single(changes.Removed).Ip);
        Assert.Equal(4, changes.Total);
        Assert.False(changes.IsMinor);
        Assert.Same(changes, after.View(All).ChangesSince(before.View(All)));

        var available = after.View(Available).ChangesSince(before.View(Available));
        Assert.Equal(["10.0.0.2", "10.0.0.5"], available.Updated.Select(item => item.Host.Ip));
        Assert.Equal(["10.0.0.3", "10.0.0.4"], available.Removed.Select(key => key.Ip).Order());
        Assert.Equal(3, available.Total);
    }

    /// <summary>普通心跳不算变化。相同地址在不同可用区是不同的实例。</summary>
    [Fact]
    public void IgnoresHeartbeatsAndDistinguishesZones()
    {
        var before = new StreamSnapshot([Host(1), Host(2)]).View(All);
        Assert.True(new StreamSnapshot([Host(1) with { LastBeat = 9000 }, Host(2)]).View(All).ChangesSince(before).IsEmpty);

        var moved = new StreamSnapshot([Host(1), Host(2, "west")]).View(All).ChangesSince(before);
        Assert.Equal("west", Assert.Single(moved.Updated).Host.ClusterName);
        Assert.Equal("east", Assert.Single(moved.Removed).ClusterName);
    }
}
