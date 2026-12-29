using Orbit.Domain.Common;
using Orbit.Domain.Configuration;

namespace Orbit.UnitTests.Domain.Configuration;

/// <summary>验证配置写入前的版本、内容和大小约束。所有用例复用一个只读的第七版配置。</summary>
public sealed class ChangeTests
{
    private static readonly ConfigKey Key = new("team", "shop", "theme");
    private static readonly ConfigVersion Current = new("team", "shop", "theme", "text", "blue", 7, 1);

    /// <summary>版本匹配时，内容不变但类型变化也需要新版本，完全相同的请求不写入。</summary>
    [Theory]
    [InlineData("text", "blue", false)]
    [InlineData("yaml", "blue", true)]
    [InlineData("text", "green", true)]
    [InlineData("text", null, true)]
    public void MatchingRevisionOnlyWritesARealChange(string type, string? content, bool expected)
    {
        var change = new Change(Key, type, content, Current.Revision);
        Assert.Equal(expected, change.ShouldApply(Current));
    }

    /// <summary>先检查修订号，再判断是否需要写入。过期客户端不能以重复发布或删除绕过冲突检查。</summary>
    [Theory]
    [InlineData(0, "green")]
    [InlineData(6, "blue")]
    [InlineData(6, null)]
    public void StaleRevisionsConflictEvenForNoOpOrDeletion(long revision, string? content)
    {
        var change = new Change(Key, "text", content, revision);
        var error = Assert.Throws<Fault>(() => change.ShouldApply(Current));
        Assert.Equal(Failure.Conflict, error.Kind);
    }

    /// <summary>当前配置不存在时，仅允许省略版本要求或指定零版本，不能沿用旧配置的正修订号。</summary>
    [Fact]
    public void RevisionZeroCreatesOnlyWhenAbsent()
    {
        var change = new Change(Key, "text", "green", 0);
        Assert.True(change.ShouldApply(null));
        var error = Assert.Throws<Fault>(() => (change with { ExpectedRevision = 7 }).ShouldApply(null));
        Assert.Equal(Failure.Conflict, error.Kind);
    }

    /// <summary>空字符串是可发布的内容，null 代表删除。删除后当前版本为 0。</summary>
    [Fact]
    public void EmptyContentIsDistinctFromATombstone()
    {
        var empty = new Change(Key, "text", "", null);
        var deletion = empty with { Content = null };

        Assert.True(empty.ShouldApply(null));
        Assert.False(deletion.ShouldApply(null));
        Assert.True(deletion.ShouldApply(Current));
    }

    /// <summary>不受支持的类型和内嵌空字符都应在写入存储前被拒绝。</summary>
    [Theory]
    [InlineData("unknown", "blue")]
    [InlineData("text", "part\0end")]
    public void RejectsUnknownTypesAndEmbeddedNul(string type, string content)
    {
        var change = new Change(Key, type, content, null);
        var error = Assert.Throws<Fault>(() => change.ShouldApply(null));
        Assert.Equal(Failure.Invalid, error.Kind);
    }

    /// <summary>使用多字节正文验证 256 KiB 可以写入，额外一个字节会得到专门的超限错误。</summary>
    [Fact]
    public void SizeLimitIsInclusiveAndMeasuredInUtf8Bytes()
    {
        // 87,381 个三字节汉字与 1 个 ASCII 字符恰好占 256 KiB。
        var content = new string('中', 87_381) + "a";
        var atLimit = new Change(Key, "text", content, null);
        var overLimit = atLimit with { Content = content + "b" };

        Assert.True(atLimit.ShouldApply(null));
        var error = Assert.Throws<Fault>(() => overLimit.ShouldApply(null));
        Assert.Equal(Failure.TooLarge, error.Kind);
    }
}
