using Orbit.Domain.Common;
using Orbit.Domain.Configuration;

namespace Orbit.UnitTests.Domain.Configuration;

/// <summary>键与字节独立计量，边界以明文的 UTF-8 实际长度为准。</summary>
public sealed class ConfigQuotaTests
{
    [Fact]
    public void AccountsForEmptyAndMultibyteValues()
    {
        var start = new ConfigQuota("dev", 1, 7, 0, 0);
        var next = start.Replace(null, "");
        Assert.Equal((1L, 0L), (next.UsedKeys, next.UsedBytes));
        var full = next.Replace("", "中📦");
        Assert.Equal(7, full.UsedBytes);
        Assert.Equal(start, full.Replace("中📦", null));
    }

    [Theory]
    [InlineData(-1L, 3L, Failure.Invalid)]
    [InlineData(0L, 9007199254740992L, Failure.Invalid)]
    [InlineData(2L, 2L, Failure.Conflict)]
    [InlineData(1L, 0L, Failure.Conflict)]
    public void ValidatesLimitsAgainstUsage(long count, long bytes, Failure kind)
    {
        var q = new ConfigQuota("dev", count, bytes, 2, 3);
        Assert.Equal(kind, Assert.Throws<Fault>(() => q.Check()).Kind);
    }
}
