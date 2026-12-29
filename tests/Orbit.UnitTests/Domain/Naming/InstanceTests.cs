using Orbit.Domain.Common;
using Orbit.Domain.Naming;

namespace Orbit.UnitTests.Domain.Naming;

/// <summary>验证实例注册、编辑及按心跳时间计算的可用性。所有时间均相对同一个注册时刻。</summary>
public sealed class InstanceTests
{
    private const long RegisteredAt = 100_000;
    private static readonly LeasePolicy Policy = new(15_000, 30_000);
    private static readonly InstanceKey Key = new(new("team", "shop", "orders"), "east", "127.0.0.1", 8080);
    private static readonly InstancePatch Defaults = new(null, null, null, null, null);

    /// <summary>分别读取两个阈值前一毫秒和阈值时刻。预期值 null 表示实例已过期，不再出现在结果中。</summary>
    [Theory]
    [InlineData(14_999, true)]
    [InlineData(15_000, false)]
    [InlineData(29_999, false)]
    [InlineData(30_000, null)]
    public void LeaseChangesStateAtExactDeadlines(int elapsed, bool? expectedHealth)
    {
        var host = Instance.Apply(Key, null, Defaults, RegisteredAt);

        var view = host.At(RegisteredAt + elapsed, Policy);

        Assert.Equal(expectedHealth, view?.Healthy);
        Assert.True(host.Healthy); // 读取状态不应修改存储的实例。
    }

    /// <summary>持久实例的健康由管理操作维护，经过多个租期仍保留原记录。</summary>
    [Fact]
    public void PersistentInstanceIgnoresHeartbeatTimeouts()
    {
        var host = Instance.Apply(Key, null, Defaults with { Ephemeral = false }, RegisteredAt);
        Assert.Same(host, host.At(RegisteredAt + 60_000, Policy));
    }

    /// <summary>短租期要缩短续约间隔，较长租期仍须遵守五秒上限。</summary>
    [Theory]
    [InlineData(1_800, 600)]
    [InlineData(30_000, 5_000)]
    public void BeatIntervalIsOneThirdOfTimeoutCappedAtFiveSeconds(int timeout, int expected) =>
        Assert.Equal(expected, new LeasePolicy(timeout, 60_000).BeatIntervalMs);

    /// <summary>验证健康、启用、权重三个条件独立生效，零权重合法但不接收流量。</summary>
    [Theory]
    [InlineData(false, true, 1, false)]
    [InlineData(true, false, 1, false)]
    [InlineData(true, true, 0, false)]
    [InlineData(true, true, 0.25, true)]
    [InlineData(true, true, 10_000, true)]
    public void AvailabilityRequiresHealthEnabledAndPositiveWeight(
        bool enabled, bool healthy, double weight, bool expected)
    {
        var patch = Defaults with { Enabled = enabled, Healthy = healthy, Weight = weight };
        Assert.Equal(expected, Instance.Apply(Key, null, patch, RegisteredAt).IsAvailable());
    }

    /// <summary>覆盖数值上下界之外的权重及无法用普通范围比较完整排除的非有限值。</summary>
    [Theory]
    [InlineData(-0.1)]
    [InlineData(10_000.1)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void RejectsInvalidWeight(double weight)
    {
        var patch = Defaults with { Weight = weight };
        var error = Assert.Throws<Fault>(() => Instance.Apply(Key, null, patch, RegisteredAt));
        Assert.Equal(Failure.Invalid, error.Kind);
    }

    /// <summary>未提供可选字段时，保留服务和实例联合标识，并从注册时间开始计算临时租约。</summary>
    [Fact]
    public void NewInstanceRoundTripsIdentityAndDefaultsToAnAvailableLease()
    {
        var host = Instance.Apply(Key, null, Defaults, RegisteredAt);

        Assert.Equal(Key, host.Identity());
        Assert.Equal(RegisteredAt, host.LastBeat);
        Assert.True(host.Ephemeral);
        Assert.True(host.IsAvailable());
        Assert.Equal(1d, host.Weight);
        Assert.Empty(host.Metadata);
    }

    /// <summary>仅更新权重时，不能顺带启用实例、清空元数据或延长租约。</summary>
    [Fact]
    public void EditingWeightPreservesStateAndDoesNotRenewTheLease()
    {
        var patch = new InstancePatch(1, false, false, true, new() { ["release"] = "canary" });
        var host = Instance.Apply(Key, null, patch, RegisteredAt);
        var updated = Instance.Apply(Key, host, Defaults with { Weight = 2.5 }, RegisteredAt + 100);

        Assert.Equal(2.5, updated.Weight);
        Assert.Equal("canary", updated.Metadata["release"]);
        Assert.False(updated.Enabled);
        Assert.False(updated.Healthy);
        Assert.Equal(RegisteredAt, updated.LastBeat);
    }

    /// <summary>持久实例改为临时实例时重置起算时间。显式空字典表示清空元数据。</summary>
    [Fact]
    public void SwitchingToEphemeralStartsANewLeaseAndAllowsClearingMetadata()
    {
        var initial = Defaults with { Ephemeral = false, Metadata = new() { ["region"] = "east" } };
        var host = Instance.Apply(Key, null, initial, RegisteredAt);
        var now = RegisteredAt + 60_000;
        var updated = Instance.Apply(Key, host, Defaults with { Ephemeral = true, Metadata = [] }, now);

        Assert.Empty(updated.Metadata);
        Assert.Equal(now, updated.LastBeat);
        Assert.NotNull(updated.At(now, Policy));
    }
}
