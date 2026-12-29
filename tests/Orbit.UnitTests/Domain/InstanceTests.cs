namespace Orbit.UnitTests.Domain;

public sealed class InstanceTests
{
    private const long RegisteredAt = 100_000;
    private static readonly LeasePolicy Policy = new(15_000, 30_000);
    private static readonly InstanceKey Key = new(new("team", "shop", "orders"), "east", "127.0.0.1", 8080);
    private static readonly InstancePatch Defaults = new(null, null, null, null, null);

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

    [Fact]
    public void PersistentInstanceIgnoresHeartbeatTimeouts()
    {
        var host = Instance.Apply(Key, null, Defaults with { Ephemeral = false }, RegisteredAt);
        Assert.Same(host, host.At(RegisteredAt + 60_000, Policy));
    }

    [Theory]
    [InlineData(1_800, 600)]
    [InlineData(30_000, 5_000)]
    public void BeatIntervalIsOneThirdOfTimeoutCappedAtFiveSeconds(int timeout, int expected) =>
        Assert.Equal(expected, new LeasePolicy(timeout, 60_000).BeatIntervalMs);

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
