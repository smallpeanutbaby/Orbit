using Orbit.Domain.Common;
using Orbit.Domain.Configuration;

namespace Orbit.UnitTests.Domain.Configuration;

/// <summary>检查申请的状态转换和分桶稳定性，独立于数据库、时钟和角色解析。</summary>
public sealed class ConfigReleaseTests
{
    private static readonly ConfigKey Key = new("prod", "shop", "color");
    private static readonly Change Edit = new(Key, "text", "violet", 7);
    private static readonly ConfigVersion Current = new("prod", "shop", "color", "text", "red", 7, 5);

    /// <summary>创建和删除只能一次全量生效。更新也必须给出基线修订和有效百分比。</summary>
    [Fact]
    public void InvalidCandidateCannotEnterApproval()
    {
        void Invalid(Change change, ConfigVersion? current, int percentage) =>
            Assert.Throws<Fault>(() => ConfigRelease.Submit(change, current, percentage, "alice", 10));

        Invalid(Edit with { ExpectedRevision = null }, Current, 100);
        Invalid(Edit with { ExpectedRevision = 0 }, null, 20);
        Invalid(Edit with { Content = null }, Current, 20);
        Invalid(Edit, Current, 0);
        Invalid(Edit, Current, 101);
        Invalid(Edit with { Content = "red" }, Current, 100);
    }

    /// <summary>审核者必须独立。已通过、已驳回或已撤销的申请不可再次生效。</summary>
    [Theory]
    [InlineData("approve", "bob", "published")]
    [InlineData("reject", "bob", "rejected")]
    [InlineData("cancel", "alice", "cancelled")]
    public void ClosedApplicationCannotBeReplayed(string action, string actor, string final)
    {
        var pending = ConfigRelease.Submit(Edit, Current, 100, "alice", 10);
        Assert.Throws<Fault>(() => pending.Decide("approve", "Alice", 11));
        Assert.Throws<Fault>(() => pending.Decide("cancel", "stranger", 11));
        var result = pending.Decide(action, actor, 12);
        Assert.Equal(final, result.Status);
        Assert.Throws<Fault>(() => result.Decide("approve", "bob", 13));
        Assert.Throws<Fault>(() => result.Decide("promote", "bob", 13));
        Assert.Throws<Fault>(() => result.Decide("cancel", "alice", 13));
    }

    /// <summary>增大百分比时已命中的客户端仍然命中，基线变化后停止命中。</summary>
    [Fact]
    public void BucketsOnlyDependOnClientAndAddress()
    {
        var small = new Canary(Key, 1, 20, 7);
        var large = new Canary(Key, 2, 50, 7);
        var clients = Enumerable.Range(1, 100).Select(n => new ConfigReader($"instance-{n}", null, ClientLabels.None)).ToArray();
        var selected = clients.Where(c => small.Matches(c, 7)).ToArray();
        Assert.NotEmpty(selected);
        Assert.NotEqual(clients.Length, selected.Length);
        Assert.All(selected, c => Assert.True(large.Matches(c, 7)));
        Assert.All(clients, c => Assert.False(large.Matches(c, 8)));
        Assert.NotEqual(small.Revision, large.Revision);
    }

    /// <summary>指定客户端时可以不带百分比，但不能写成全量。首次创建和删除仍不允许灰度。</summary>
    [Fact]
    public void TargetsReplaceOrExtendThePercentage()
    {
        var targets = CanaryTargets.Create(["10.0.1.8"], null);
        Assert.Equal(0, ConfigRelease.Submit(Edit, Current, null, "alice", 10, targets).Percentage);
        Assert.Equal(30, ConfigRelease.Submit(Edit, Current, 30, "alice", 10, targets).Percentage);
        Assert.Equal(100, ConfigRelease.Submit(Edit, Current, null, "alice", 10).Percentage);
        Assert.Throws<Fault>(() => ConfigRelease.Submit(Edit, Current, 100, "alice", 10, targets));
        Assert.Throws<Fault>(() => ConfigRelease.Submit(Edit with { ExpectedRevision = 0 }, null, null, "alice", 10, targets));
        Assert.Throws<Fault>(() => ConfigRelease.Submit(Edit with { Content = null }, Current, null, "alice", 10, targets));
        var pending = ConfigRelease.Submit(Edit, Current, null, "alice", 10, targets);
        Assert.Equal("canary", pending.Decide("approve", "bob", 11).Status);
    }
}
