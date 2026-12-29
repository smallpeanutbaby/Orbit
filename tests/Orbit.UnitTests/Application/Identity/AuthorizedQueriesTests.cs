using Orbit.Application.Abstractions;
using Orbit.Application.Naming;
using Orbit.Application.Operations;
using Orbit.Domain.Identity;
using Orbit.Domain.Naming;
using Orbit.UnitTests.Support;

namespace Orbit.UnitTests.Application.Identity;

/// <summary>验证列表查询、概览和服务分页对相同授权给出一致的范围。</summary>
public sealed class AuthorizedQueriesTests
{
    private static readonly Permissions Policy = Permissions.Scoped([
        new("team", "shop", "config", "price", "metadata"),
        new("team", "*", "service", "orders", "read"),
        new("team", "lab", "service", "*", "write")
    ]);

    /// <summary>分组筛选时必须区分全量、指定服务名和完全不可见。</summary>
    [Fact]
    public void PagePredicateIsResolvedBeforeCounting()
    {
        var filter = new ServiceFilter("team", "shop", 1, 10, Policy);
        Assert.Equal("orders", Assert.Single(filter.AllowedNames()!));
        Assert.Null((filter with { Group = "lab" }).AllowedNames());
        Assert.Empty((filter with { NamespaceId = "private" }).AllowedNames()!);
        Assert.Null((filter with { Permissions = Permissions.BuiltIn("reader") }).AllowedNames());
    }

    /// <summary>动态账号只看到授权空间的资源，不返回他人的操作与集群节点。</summary>
    [Fact]
    public async Task OverviewCannotRevealOtherResourcesOrAudit()
    {
        var store = new TestStore();
        store.Namespaces["private"] = new("private", "internal");
        store.Namespaces["team"] = new("team", "orders");
        store.Versions[new("team", "shop", "price")] = new("team", "shop", "price", "text", "123", 1, 1);
        store.Versions[new("team", "shop", "other")] = new("team", "shop", "other", "text", "234", 2, 1);
        foreach (var name in new[] { "orders", "internal" })
        {
            var key = new InstanceKey(new("team", "shop", name), "east", "127.0.0.1", 8080);
            store.Instances[key] = Instance.Apply(key, null, new(null, null, null, null, null), store.Now);
        }
        await store.Audit("team", "instance.register", "internal", "operator");
        store.Members["node"] = new("alpha", "node", "http://localhost", "1", store.Now, 1000, "id");

        var scope = new UserScope("alpha", "alice");
        var snapshot = await new ConsoleService(store).Overview(scope, "team", Policy, default);
        Assert.Equal("team", Assert.Single(snapshot.Spaces).NamespaceId);
        Assert.Equal("price", Assert.Single(snapshot.Configs).Key);
        Assert.Equal("orders", Assert.Single(snapshot.Instances).ServiceName);
        Assert.Empty(snapshot.Nodes);
        Assert.Empty(snapshot.Events);
    }
}
