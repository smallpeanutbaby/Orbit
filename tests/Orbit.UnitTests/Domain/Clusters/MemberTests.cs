using Orbit.Domain.Clusters;

namespace Orbit.UnitTests.Domain.Clusters;

/// <summary>区分服务端节点的在线状态与业务实例的健康状态。时间戳取固定毫秒值。</summary>
public sealed class MemberTests
{
    /// <summary>零时间戳表示尚无有效心跳。等于超时阈值时节点已经离线。</summary>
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
