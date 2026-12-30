using Orbit.Domain.Clusters;
using Orbit.Domain.Common;

namespace Orbit.UnitTests.Domain.Clusters;

/// <summary>写入确认必须来自同一共识组，允许失败请求消耗修订号，禁止重用过时应答。</summary>
public sealed class WriteFenceTests
{
    [Theory]
    [InlineData("two", "db", 44)]
    [InlineData("one", "db", 30)]
    [InlineData("one", "db", 29)]
    [InlineData("one", "", 31)]
    public void RejectsInvalidOrStaleAcknowledgements(string group, string owner, long revision)
    {
        var current = new WriteFence("one", "db", 30);
        var error = Assert.Throws<Fault>(() => current.Advance(group, owner, revision));
        Assert.Equal(Failure.Unavailable, error.Kind);
    }

    [Fact]
    public void TransferRequiresNewerConfirmation()
    {
        var before = new WriteFence("one", "db", 30);
        Assert.Equal(new WriteFence("one", "next", 48), before.Advance("one", "next", 48));
        Assert.Equal("db", before.OwnerId);
    }
}
