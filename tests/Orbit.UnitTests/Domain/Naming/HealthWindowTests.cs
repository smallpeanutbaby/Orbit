using Orbit.Domain.Naming;

namespace Orbit.UnitTests.Domain.Naming;

/// <summary>连续成功、连续失败分别越过门槛才切换状态。</summary>
public sealed class HealthWindowTests
{
    [Fact]
    public void OppositeResultClearsStreak()
    {
        var window = new HealthWindow();
        Assert.Null(window.Observe(false, 2, 3));
        Assert.Null(window.Observe(false, 2, 3));
        Assert.Null(window.Observe(true, 2, 3));
        Assert.Null(window.Observe(false, 2, 3));
        Assert.Null(window.Observe(false, 2, 3));
        Assert.False(window.Observe(false, 2, 3));
        Assert.Null(window.Observe(true, 2, 3));
        Assert.True(window.Observe(true, 2, 3));
    }
}
