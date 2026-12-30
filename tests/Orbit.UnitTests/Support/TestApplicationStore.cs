using Orbit.Application.Applications;
using Orbit.Domain.Applications;
using Orbit.Domain.Configuration;
using Orbit.Domain.Identity;
using Orbit.Domain.Naming;

namespace Orbit.UnitTests.Support;

/// <summary>提供空间内的应用资料与声明式关联，在同一个测试会话中读取真实用例生成的资源。</summary>
internal sealed class TestApplicationStore(TestStore store) : IApplicationStore
{
    private readonly Dictionary<(string, string), ManagedApplication> _items = [];
    public Dictionary<string, AccountLink> ServiceAccounts { get; } = [];

    public Task<List<ManagedApplication>> List(string ns) => Task.FromResult(
        _items.Values.Where(x => x.NamespaceId == ns).OrderBy(x => x.Code, StringComparer.Ordinal).ToList());

    public Task<List<AccountLink>> Accounts(IReadOnlyList<string> usernames) =>
        Task.FromResult(ServiceAccounts.Values.Where(a => usernames.Contains(a.Username)).ToList());

    public Task<List<Instance>> Instances(string ns, IReadOnlyList<ServiceLink> services) => Task.FromResult(
        store.Instances.Values.Where(h => h.NamespaceId == ns && services.Contains(new(h.GroupName, h.ServiceName))).ToList());

    public async Task<List<ConfigMetadata>> Configs(string ns, IReadOnlyList<ConfigLink> configs) =>
        (await store.ConfigMetadata(ns)).Where(x => configs.Contains(new(x.Group, x.Key))).ToList();

    public async Task<List<ReleaseSummary>> Releases(string ns, IReadOnlyList<ConfigLink> configs)
    {
        if (configs.Count == 0) return [];
        var rules = configs.Select(c => new ResourceGrant(ns, c.Group, "config", c.Key, "read")).ToArray();
        return await store.Releases.List(ns, null, Permissions.Scoped(rules));
    }

    public Task Save(ManagedApplication app)
    {
        _items[(app.NamespaceId, app.Code)] = app;
        return Task.CompletedTask;
    }

    public Task Delete(string ns, string code)
    {
        _items.Remove((ns, code));
        return Task.CompletedTask;
    }
}
