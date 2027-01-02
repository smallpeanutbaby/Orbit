using Orbit.Application.Abstractions;
using Orbit.Domain.Configuration;
using Orbit.Domain.Streaming;

namespace Orbit.Application.Streaming;

/// <summary>把监听者收到的修订号与当前的正式版和灰度版本比较。</summary>
public sealed class RevisionCheck(IOrbitStore store)
{
    /// <summary>补充一页订阅中各修订号的状态。</summary>
    public async Task<SubscriptionPage> Apply(UserScope scope, SubscriptionFilter filter, SubscriptionPage page, CancellationToken ct)
    {
        ConfigKey Key(Subscription row) => new(row.NamespaceId, row.Group, row.Name);
        var only = filter.Single;
        ConfigKey[] keys = [.. page.Items.Where(row => row.Revision is not null).Select(Key).Concat(only is { } key ? new[] { key } : []).Distinct()];
        if (keys.Length == 0) return page;
        var (revisions, candidates) = await store.Read(scope.ClusterId, async db =>
            (await db.Revisions(keys), await db.Releases.Canaries(keys)), ct);
        // 正式版变化后，旧灰度不再命中任何客户端。
        var canaries = candidates.Where(canary => canary.ExpectedRevision == revisions.GetValueOrDefault(canary.Key))
            .ToLookup(canary => canary.Key, canary => canary.Revision);

        RevisionState? State(ConfigKey key, long? revision) => revision is not { } value ? null
            : value == revisions.GetValueOrDefault(key) ? RevisionState.Current
            : canaries[key].Contains(value) ? RevisionState.Canary : RevisionState.Behind;

        return page with
        {
            Items = [.. page.Items.Select(row => row.Revision is null ? row : row with { State = State(Key(row), row.Revision) })],
            Versions = only is { } single ? [.. page.Versions!.Select(count => count with { State = State(single, count.Revision) })] : null,
            Latest = only is { } target ? revisions.GetValueOrDefault(target) : null
        };
    }
}
