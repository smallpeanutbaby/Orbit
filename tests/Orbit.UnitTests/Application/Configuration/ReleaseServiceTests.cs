using Orbit.Application.Abstractions;
using Orbit.Application.Configuration;
using Orbit.Application.Streaming;
using Orbit.Domain.Common;
using Orbit.Domain.Configuration;
using Orbit.UnitTests.Support;

namespace Orbit.UnitTests.Application.Configuration;

/// <summary>在固定时间的测试存储上验证用例间交互，覆盖灰度、监听、版本冲突与强制审批。</summary>
public sealed class ReleaseServiceTests
{
    private static readonly UserScope Author = new("east", "alice");
    private static readonly UserScope Reviewer = new("east", "bob");
    private static readonly ConfigKey Key = new("prod", "shop", "theme");
    private static readonly Change Edit = new(Key, "text", "new", 7);
    private readonly TestStore _db = new();
    private readonly ConfigurationCenter _center;
    private readonly ReleaseService _service;

    public ReleaseServiceTests()
    {
        _db.Versions[Key] = new("prod", "shop", "theme", "text", "stable", 7, 5);
        _center = new(_db, new ChangeFeed(_db, new StreamSignal()));
        _service = new(_db);
    }

    /// <summary>灰度读取和监听必须选择同一修订。撤销回到原修订，放量产生新稳定修订。</summary>
    [Theory]
    [InlineData("cancel", "stable", 7)]
    [InlineData("promote", "new", 8)]
    public async Task ReadAndWatchFollowTheSameCandidate(string action, string final, long revision)
    {
        var release = await _service.Submit(Author, Edit, 50, null, default);
        Assert.Equal("prod", _db.Guard);
        await _service.Decide(Reviewer, "prod", release.Id, "approve", default);
        var canary = Assert.Single(await _db.Releases.Canaries([Key]));
        var client = Enumerable.Range(0, 100).Select(i => new ConfigReader($"device-{i}", null, ClientLabels.None))
            .First(reader => canary.Matches(reader, 7));

        var current = await _center.Get(Author, Key, default, client);
        Assert.Equal(("new", canary.Revision), (current.Content, current.Revision));
        Assert.Equal("stable", (await _center.Get(Author, Key, default)).Content);
        var changed = (await _center.Listen(Author, [new(Key, 7)], 0, default, client)).Items;
        Assert.Equal(canary.Revision, Assert.Single(changed).Revision);
        Assert.Empty((await _center.Listen(Author, [new(Key, canary.Revision)], 0, default, client)).Items);
        await Assert.ThrowsAsync<Fault>(() => _center.Publish(Author, Edit, default));

        await _service.Decide(Reviewer, "prod", release.Id, action, default);
        var stable = await _center.Get(Author, Key, default, client);
        Assert.Equal((final, revision), (stable.Content, stable.Revision));
        var notification = (await _center.Listen(Author, [new(Key, canary.Revision)], 0, default, client)).Items;
        Assert.Equal(revision, Assert.Single(notification).Revision);
        Assert.Equal("release." + action, _db.AuditLog.Last().Action);
    }

    /// <summary>两个候选同时灰度。放量其中一个后，其他候选结束并写入审计，之后可以直接发布。</summary>
    [Fact]
    public async Task PromotingOneCandidateEndsTheOthers()
    {
        async Task<ConfigRelease> Start(string content, int percentage, int priority)
        {
            var submitted = await _service.Submit(Author, Edit with { Content = content }, percentage, null, default, priority);
            return await _service.Decide(Reviewer, "prod", submitted.Id, "approve", default);
        }
        var narrow = await Start("red", 10, 80);
        var wide = await Start("green", 60, 20);
        await Assert.ThrowsAsync<Fault>(() => Start("grey", 5, 10));
        var full = await _service.Submit(Author, Edit with { Content = "full" }, 100, null, default);
        await Assert.ThrowsAsync<Fault>(() => _service.Decide(Reviewer, "prod", full.Id, "approve", default));

        var seen = new HashSet<string>();
        for (var i = 0; i < 200; i++)
        {
            var reader = new ConfigReader($"device-{i}", null, ClientLabels.None);
            var chosen = await _center.Get(Author, Key, default, reader);
            var notified = Assert.Single((await _center.Listen(Author, [new(Key, 0)], 0, default, reader)).Items);
            Assert.Equal(chosen.Revision, notified.Revision);
            seen.Add(chosen.Content);
        }
        Assert.Equal(["green", "red", "stable"], seen.Order());

        await _service.Decide(Reviewer, "prod", wide.Id, "promote", default);
        Assert.Equal("cancelled", (await _service.Get(Author, "prod", narrow.Id, default)).Status);
        Assert.Empty(await _db.Releases.Canaries([Key]));
        Assert.Contains(_db.AuditLog, entry => entry.Action == "release.cancel" && entry.Target.EndsWith($"#{narrow.Id}"));
        Assert.NotNull(await _center.Publish(Author, new(Key, "text", "next", 8), default));
    }

    /// <summary>提交之后有并发修改，旧提案审核失败，不更新审批状态和审计。</summary>
    [Fact]
    public async Task ConcurrentChangeInvalidatesPendingRelease()
    {
        var release = await _service.Submit(Author, Edit, 100, null, default);
        await _center.Publish(Author, Edit with { Content = "other" }, default);
        await Assert.ThrowsAsync<Fault>(() => _service.Decide(Reviewer, "prod", release.Id, "approve", default));
        Assert.Equal("pending", (await _service.Get(Author, "prod", release.Id, default)).Status);
        Assert.Equal("other", _db.Versions[Key].Content);
        Assert.Equal(2, _db.AuditLog.Count);
    }

    /// <summary>直接修改、批量导入与恢复均执行审批策略，批准后的申请仍可正常落库。</summary>
    [Fact]
    public async Task ApprovalPolicyCoversAllDirectWrites()
    {
        var locked = new ConfigurationCenter(_db, new ChangeFeed(_db, new StreamSignal()), new ReleasePolicy(true));
        await Assert.ThrowsAsync<Fault>(() => locked.Publish(Author, Edit, default));
        await Assert.ThrowsAsync<Fault>(() => locked.Publish(Author, Edit with { Content = null }, default));
        await Assert.ThrowsAsync<Fault>(() => locked.Import(Author, "prod", [Edit], default));
        await Assert.ThrowsAsync<Fault>(() => locked.Restore(Author, Key, 7, 7, default));
        Assert.Empty(_db.Changes);
        var release = await _service.Submit(Author, Edit, 100, null, default);
        await _service.Decide(Reviewer, "prod", release.Id, "approve", default);
        Assert.Single(_db.Changes);
        Assert.Equal("new", _db.Versions[Key].Content);
    }
}
