using Orbit.Application.Abstractions;
using Orbit.Application.Configuration;
using Orbit.Application.Streaming;
using Orbit.Domain.Common;
using Orbit.Domain.Configuration;
using Orbit.UnitTests.Support;

namespace Orbit.UnitTests.Application.Configuration;

/// <summary>检查配置中心向存储层发出的变更、审计和监听请求，使用零超时完成一次确定性的版本比较。</summary>
public sealed class ConfigurationCenterTests
{
    private static readonly UserScope Scope = new("alpha", "maintainer");
    private static readonly ConfigKey Key = new("team", "shop", "theme");
    private readonly TestStore _store = new();
    private readonly ConfigurationCenter _center;

    public ConfigurationCenterTests()
    {
        _center = new(_store, new ChangeFeed(_store, new StreamSignal()));
        _store.Versions[Key] = new("team", "shop", "theme", "text", "blue", 7, 1);
    }

    /// <summary>版本冲突抛错，内容完全相同的重试返回原版本。两种情况都不能产生新版本或审计记录。</summary>
    [Fact]
    public async Task StaleWriteAndIdenticalRetryNeitherAppendNorAudit()
    {
        var change = new Change(Key, "text", "green", 6);
        var error = await Assert.ThrowsAsync<Fault>(() => _center.Publish(Scope, change, default));
        Assert.Equal(Failure.Conflict, error.Kind);

        var retry = change with { Content = "blue", ExpectedRevision = 7 };
        Assert.Equal(7, (await _center.Publish(Scope, retry, default))!.Revision);
        Assert.Empty(_store.Changes);
        Assert.Empty(_store.AuditLog);
    }

    /// <summary>发布和删除都应以命名空间为写入保护范围，审计要能关联操作者与配置键。</summary>
    [Theory]
    [InlineData("new value", "config.publish")]
    [InlineData(null, "config.delete")]
    public async Task PublishUsesTheNamespaceWriteGuardAndAuditsActorAndTarget(string? value, string action)
    {
        var change = new Change(Key, "text", value, 7);
        var snapshot = await _center.Publish(Scope, change, default);
        if (value is null) Assert.Null(snapshot);
        else
        {
            Assert.Equal(value, snapshot!.Content);
            Assert.Equal(8, snapshot.Revision);
        }

        Assert.Equal(Scope.ClusterId, _store.Cluster);
        Assert.Equal(Key.NamespaceId, _store.Guard);
        Assert.Equal(change, Assert.Single(_store.Changes));
        var audit = Assert.Single(_store.AuditLog);
        Assert.Equal((action, "shop/theme", Scope.Actor), (audit.Action, audit.Target, audit.Actor));
    }

    /// <summary>同一键的多个监听条件要分别比较。返回当前修订号，已删除的键只通知仍持有旧值的监听方。</summary>
    [Fact]
    public async Task ListenerComparesEveryProbeAndTreatsMissingContentAsRevisionZero()
    {
        var stale = new Watch(Key, 5);
        var deleted = new Watch(Key with { Name = "old" }, 2);
        Watch[] watches = [new(Key, 7), stale, deleted, new(deleted.Key, 0)];

        var changed = (await _center.Listen(Scope, watches, timeoutMs: 0, default)).Items;

        Assert.Equal(new[] { new Watch(Key, 7), new Watch(deleted.Key, 0) }, changed);
    }

    /// <summary>空监听批次和超过 256 项的批次都应在查询前被拒绝。</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(257)]
    public async Task RejectsWatchBatchesOutsideTheSupportedRange(int count)
    {
        var probes = Enumerable.Repeat(new Watch(Key, 0), count).ToArray();
        var error = await Assert.ThrowsAsync<Fault>(() => _center.Listen(Scope, probes, 0, default));
        Assert.Equal(Failure.Invalid, error.Kind);
    }

    /// <summary>说明不属于正文。单独修改时不产生新版本，与正文一起提交时分别记录，未变化时不重复审计。</summary>
    [Fact]
    public async Task DescriptionChangesNeverCreateARevision()
    {
        Assert.Equal("页面主题", await _center.Describe(Scope, Key, " 页面主题 ", default));
        Assert.Equal("页面主题", await _center.Describe(Scope, Key, "页面主题", default));
        Assert.Empty(_store.Changes);
        Assert.Equal(["config.describe"], _store.AuditLog.Select(e => e.Action));

        var same = new Change(Key, "text", "blue", 7, "新说明");
        Assert.Equal(7, (await _center.Publish(Scope, same, default))!.Revision);
        Assert.Equal("新说明", _store.Descriptions[Key]);
        // 不提供说明的发布保留原来的说明。
        await _center.Publish(Scope, same with { Content = "green", Description = null }, default);
        Assert.Equal("新说明", _store.Descriptions[Key]);
    }

    [Fact]
    public async Task DescriptionRequiresAnExistingConfigAndBoundedText()
    {
        var missing = await Assert.ThrowsAsync<Fault>(() => _center.Describe(Scope, Key with { Name = "none" }, "x", default));
        Assert.Equal(ErrorCode.ConfigNotFound, missing.Code);
        foreach (var invalid in new[] { new string('长', 401), "a\0b" })
            Assert.Equal(ErrorCode.InvalidRequest,
                (await Assert.ThrowsAsync<Fault>(() => _center.Describe(Scope, Key, invalid, default))).Code);
        // 说明无效时正文也不能发布。
        await Assert.ThrowsAsync<Fault>(() => _center.Publish(Scope,
            new Change(Key, "text", "green", 7, new string('长', 401)), default));
        Assert.Empty(_store.Changes);
    }

    /// <summary>批量删除必须写明修订号，并且不能混入发布内容或其他命名空间。</summary>
    [Fact]
    public async Task BatchDeleteRequiresRevisionsAndASingleNamespace()
    {
        var item = new Change(Key, "text", null, 7);
        Change[][] invalid =
        [
            [], [item, item], [item with { ExpectedRevision = null }], [item with { ExpectedRevision = 0 }],
            [item with { Content = "" }], [item with { Key = Key with { NamespaceId = "other" } }]
        ];
        foreach (var items in invalid)
            Assert.Equal(ErrorCode.InvalidRequest,
                (await Assert.ThrowsAsync<Fault>(() => _center.Delete(Scope, "team", items, default))).Code);
        Assert.Equal(1, await _center.Delete(Scope, "team", [item], default));
        Assert.Null(Assert.Single(_store.Changes).Content);
    }

    [Fact]
    public async Task BatchDeleteCannotBypassApproval()
    {
        var center = new ConfigurationCenter(_store, new ChangeFeed(_store, new StreamSignal()), new ReleasePolicy(true));
        var error = await Assert.ThrowsAsync<Fault>(() => center.Delete(Scope, "team", [new Change(Key, "text", null, 7)], default));
        Assert.Equal(ErrorCode.ApprovalRequired, error.Code);
        // 说明不影响应用读到的内容，可以直接修改。
        Assert.Equal("说明", await center.Describe(Scope, Key, "说明", default));
    }
}
