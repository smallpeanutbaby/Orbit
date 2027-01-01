using Orbit.Domain.Identity;
using Orbit.Application.Configuration;
using Orbit.Domain.Configuration;

namespace Orbit.UnitTests.Support;

/// <summary>保留申请历史作为断言依据，状态规则复用真实领域模型。</summary>
internal sealed class TestReleaseStore : IReleaseStore
{
    private readonly Dictionary<long, ConfigRelease> _rows = [];

    public Task<ConfigRelease> Add(ConfigRelease proposal)
    {
        var release = proposal with { Id = _rows.Count + 1 };
        _rows.Add(release.Id, release);
        return Task.FromResult(release);
    }

    public Task Update(ConfigRelease release)
    {
        _rows[release.Id] = release;
        return Task.CompletedTask;
    }

    public Task<ConfigRelease?> Find(string ns, long id) =>
        Task.FromResult(_rows.TryGetValue(id, out var row) && row.Change.Key.NamespaceId == ns ? row : null);

    public Task<List<ReleaseSummary>> List(string ns, long? before, Permissions permissions) =>
        Task.FromResult(_rows.Values.Where(r => r.Change.Key.NamespaceId == ns && (before is null || r.Id < before))
            .Where(r => permissions.Allows(r.Change.Key)).OrderByDescending(r => r.Id).Take(50).Select(ReleaseSummary.Of).ToList());

    public Task<List<Canary>> Canaries(ConfigKey[] keys) =>
        Task.FromResult(_rows.Values.Where(r => r.Status == "canary" && keys.Contains(r.Change.Key))
            .Select(r => r.ToCanary()).ToList());

    public Task<List<Canary>> Canaries(string ns) => Task.FromResult(_rows.Values
        .Where(r => r.Status == "canary" && r.Change.Key.NamespaceId == ns).Select(r => r.ToCanary()).ToList());

    public Task<List<ConfigRelease>> Active(string ns) =>
        Task.FromResult(_rows.Values.Where(r => r.Status == "canary" && r.Change.Key.NamespaceId == ns).ToList());
}
