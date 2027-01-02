using Orbit.Application.Abstractions;
using Orbit.Application.Applications;
using Orbit.Domain.Applications;
using Orbit.Domain.Common;
using Orbit.Domain.Configuration;
using Orbit.Domain.Identity;
using Orbit.Domain.Naming;
using Orbit.UnitTests.Support;

namespace Orbit.UnitTests.Application.Applications;

/// <summary>覆盖应用写入竞态、删除保护、双向依赖和最小可见范围。</summary>
public sealed class ApplicationCatalogTests
{
    private static readonly UserScope Scope = new("primary", "sarah");
    private static readonly ManagedApplication App = new("dev", "shop", "商城", "小何", "", "1", "",
        [new("orders", "submit")], [new("sys", "theme")], [], []);
    private static readonly Permissions Admin = Permissions.BuiltIn("admin");
    private readonly TestStore _store = new();
    private readonly ApplicationCatalog _catalog;

    public ApplicationCatalogTests() => _catalog = new ApplicationCatalog(_store);

    [Fact]
    public async Task StaleUpdateAndDeleteCannotReplaceRecreatedApp()
    {
        var original = await _catalog.Save(Scope, App, null, default);
        Assert.Equal("dev", _store.Guard);
        await _catalog.Delete(Scope, "dev", "shop", original.StateTag, default);
        var current = await _catalog.Save(Scope, App, null, default);
        Assert.NotEqual(original.StateTag, current.StateTag);
        await Assert.ThrowsAsync<Fault>(() => _catalog.Save(Scope, App, null, default));
        await Assert.ThrowsAsync<Fault>(() => _catalog.Save(Scope, App, original.StateTag, default));
        await Assert.ThrowsAsync<Fault>(() => _catalog.Delete(Scope, "dev", "shop", original.StateTag, default));
        Assert.Equal(new[] { "application.create", "application.delete", "application.create" },
            _store.AuditLog.Select(a => a.Action));
        Assert.All(_store.AuditLog, a => Assert.Equal(("shop", Scope.Actor), (a.Target, a.Actor)));
    }

    [Fact]
    public async Task CyclesRenderAsEdgesAndInboundReferenceRestrictsDelete()
    {
        var shop = await _catalog.Save(Scope, App, null, default);
        await _catalog.Save(Scope, App with { Code = "erp", Services = [], DependsOn = ["shop"] }, null, default);
        await Assert.ThrowsAsync<Fault>(() => _catalog.Delete(Scope, "dev", "shop", shop.StateTag, default));
        await _catalog.Save(Scope, App with { DependsOn = ["erp"] }, shop.StateTag, default);
        var graph = await _catalog.List(Scope, "dev", Admin, default);
        Assert.Equal(new[] { new ApplicationEdge("erp", "shop"), new("shop", "erp") }, graph.Edges);
        var detail = await _catalog.Detail(Scope, "dev", "erp", Admin, default);
        Assert.Equal("shop", Assert.Single(detail.Dependents));
    }

    [Fact]
    public async Task MetadataOnlyCannotSeeAccountHiddenDependencyProposalOrHosts()
    {
        var profile = App with { Accounts = ["mobile"], DependsOn = ["erp"] };
        await _catalog.Save(Scope, App with { Code = "erp", Configs = [], Services = [] }, null, default);
        await Assert.ThrowsAsync<Fault>(() => _catalog.Save(Scope, profile, null, default));
        ((TestApplicationStore)_store.ApplicationCommands).ServiceAccounts["mobile"] = new("mobile", true, true);
        await _catalog.Save(Scope, profile, null, default);
        var key = App.Configs[0].Address("dev");
        await _store.Append([new(key, "text", "blue", 0)], 10);
        await _store.ReleaseCommands.Add(ConfigRelease.Submit(new(key, "text", "red", 1),
            await _store.Config(key), 100, "alice", _store.Now));
        var endpoint = new Instance("dev", "orders", "submit", "default", "127.0.0.1", 8000,
            1, true, true, true, [], _store.Now);
        await _store.SaveInstance(endpoint);
        await _store.SaveInstance(endpoint with { Port = 8001, LastBeat = _store.Now - _store.Lease.ExpireAfterMs });
        var all = await _catalog.Detail(Scope, "dev", "shop", Admin, default);
        Assert.Single(all.Accounts);
        Assert.Single(all.Releases);
        Assert.Equal(8000, Assert.Single(all.Instances).Port);

        var limited = Permissions.Scoped([new("dev", "sys", "config", "theme", "metadata")]);
        var graph = await _catalog.List(Scope, "dev", limited, default);
        Assert.Empty(graph.Edges);
        Assert.Empty(Assert.Single(graph.Items).DependsOn);
        var detail = await _catalog.Detail(Scope, "dev", "shop", limited, default);
        Assert.Single(detail.Configs);
        Assert.Empty(detail.Instances);
        Assert.Empty(detail.Application.Services);
        Assert.Empty(detail.Application.Accounts);
        Assert.Empty(detail.Accounts);
        Assert.Empty(detail.Releases);
        var error = await Assert.ThrowsAsync<Fault>(() => _catalog.Detail(Scope, "dev", "erp", limited, default));
        Assert.Equal(Failure.Missing, error.Kind);
    }
}
