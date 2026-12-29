namespace Orbit.UnitTests.Domain;

public sealed class MemberTests
{
    [Theory]
    [InlineData(0, 100, false)]
    [InlineData(100_000, 102_999, true)]
    [InlineData(100_000, 103_000, false)]
    public void NodeMustHaveReportedAndNotReachedItsTimeout(long lastSeen, long now, bool expected)
    {
        var node = new Member("alpha", "one", "local", "1", lastSeen, 3_000, "s1");
        Assert.Equal(expected, node.Alive(now));
    }
}
