namespace Orbit.UnitTests.Domain;

public sealed class ChangeTests
{
    private static readonly ConfigKey Key = new("team", "shop", "theme");
    private static readonly ConfigVersion Current = new("team", "shop", "theme", "text", "blue", 7, 1, "");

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

    [Fact]
    public void RevisionZeroCreatesOnlyWhenAbsent()
    {
        var change = new Change(Key, "text", "green", 0);
        Assert.True(change.ShouldApply(null));
        var error = Assert.Throws<Fault>(() => (change with { ExpectedRevision = 7 }).ShouldApply(null));
        Assert.Equal(Failure.Conflict, error.Kind);
    }

    [Fact]
    public void EmptyContentIsDistinctFromATombstone()
    {
        var empty = new Change(Key, "text", "", null);
        var deletion = empty with { Content = null };

        Assert.True(empty.ShouldApply(null));
        Assert.False(deletion.ShouldApply(null));
        Assert.NotEmpty(empty.Digest());
        Assert.Empty(deletion.Digest());
    }

    [Theory]
    [InlineData("unknown", "blue")]
    [InlineData("text", "part\0end")]
    public void RejectsUnknownTypesAndEmbeddedNul(string type, string content)
    {
        var change = new Change(Key, type, content, null);
        var error = Assert.Throws<Fault>(() => change.ShouldApply(null));
        Assert.Equal(Failure.Invalid, error.Kind);
    }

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
