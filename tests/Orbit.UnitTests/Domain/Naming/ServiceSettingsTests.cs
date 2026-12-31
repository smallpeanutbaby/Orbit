using Orbit.Domain.Common;
using Orbit.Domain.Naming;

namespace Orbit.UnitTests.Domain.Naming;

/// <summary>验证保护阈值的边界和设置的校验。</summary>
public sealed class ServiceSettingsTests
{
    private static readonly ServiceKey Service = new("team", "shop", "orders");

    /// <summary>阈值为 0 时永不保护，为 1 时只要有一个失联就保护，恰好等于阈值时不保护。</summary>
    [Theory]
    [InlineData(0, 0, 4, false)]
    [InlineData(0.5, 2, 4, false)]
    [InlineData(0.5, 1, 4, true)]
    [InlineData(1, 3, 4, true)]
    [InlineData(1, 4, 4, false)]
    [InlineData(1, 0, 0, false)]
    public void ProtectsBelowTheThreshold(double threshold, int healthy, int serving, bool expected) =>
        Assert.Equal(expected, ServiceSettings.Create(Service, threshold, null).Protects(healthy, serving));

    /// <summary>阈值超出范围、不是有限数值，或描述过长时拒绝。</summary>
    [Fact]
    public void RejectsInvalidSettings()
    {
        foreach (var threshold in new[] { -0.1, 1.1, double.NaN, double.PositiveInfinity })
            Assert.Equal(Failure.Invalid, Assert.Throws<Fault>(() => ServiceSettings.Create(Service, threshold, null)).Kind);
        Assert.Throws<Fault>(() => ServiceSettings.Create(Service, 0, new string('a', 401)));
        Assert.Equal("说明", ServiceSettings.Create(Service, 0, " 说明 ").Description);
    }
}
