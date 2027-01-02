using Orbit.Application.Abstractions;
using Orbit.Application.Streaming;
using Orbit.Domain.Configuration;
using Orbit.Domain.Streaming;
using Orbit.UnitTests.Support;

namespace Orbit.UnitTests.Application.Streaming;

/// <summary>检查监听者收到的修订号与正式版、灰度版本的比较。</summary>
public sealed class RevisionCheckTests
{
    private static readonly UserScope Scope = new("alpha", "admin");
    private static readonly ConfigKey Key = new("prod", "shop", "limits");
    private static readonly ConfigKey Other = new("prod", "shop", "other");

    /// <summary>正式版、灰度和旧版本分别标记，没有上报的不标记。只查询一个配置时才汇总。</summary>
    [Fact]
    public async Task ComparesWithTheStableAndCanaryRevisions()
    {
        var store = new TestStore();
        var old = (await store.Append([new(Key, "text", "a", 0)], 10))[0].Revision;
        var stable = (await store.Append([new(Key, "text", "b", old)], 10))[0].Revision;
        var canary = await Add(stable);
        // 提交时依据的正式版已经更换，此灰度不再命中任何客户端。
        var ended = await Add(old);
        async Task<long> Add(long baseline) => (await store.ReleaseCommands.Add(
            new(0, new(Key, "text", "c", baseline), 20, "canary", "dev", "admin", 0, 0))).ToCanary().Revision;
        var check = new RevisionCheck(store);

        Subscription[] rows = [Row(Key, stable), Row(Key, canary), Row(Key, old), Row(Key, null), Row(Other, 0), Row(Other, 5), Row(Key, ended)];
        var filter = new SubscriptionFilter("prod", StreamTarget.ConfigKind, null, null, null, 1, 50);
        var page = await check.Apply(Scope, filter, new(7, 1, 50, rows), default);
        Assert.Equal([RevisionState.Current, RevisionState.Canary, RevisionState.Behind, null, RevisionState.Current,
            RevisionState.Behind, RevisionState.Behind],
            page.Items.Select(row => row.State));
        Assert.Null(page.Versions);

        // 汇总包含其他页，不依赖本页的内容。
        filter = filter with { Group = Key.Group, Name = Key.Name };
        page = await check.Apply(Scope, filter, new(4, 3, 50, [], [new(canary, 1), new(stable, 2), new(null, 1)]), default);
        Assert.Equal(stable, page.Latest);
        Assert.Equal([(canary, 1, RevisionState.Canary), (stable, 2, RevisionState.Current), (null, 1, null)],
            page.Versions!.Select(item => (item.Revision, item.Clients, item.State)));
    }

    private static Subscription Row(ConfigKey key, long? revision) => new("id", key.NamespaceId, StreamTarget.ConfigKind, key.Group,
        key.Name, "app", "client", "reader", "node-1", 0, 0, "sse", false, revision);
}
