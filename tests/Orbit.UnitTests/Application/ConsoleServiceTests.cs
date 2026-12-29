using Orbit.Application.Operations;

namespace Orbit.UnitTests.Application;

public sealed class ConsoleServiceTests
{
    private static readonly UserScope Scope = new("alpha", "admin");
    private readonly TestStore _store = new();

    [Theory]
    [InlineData("public", Failure.Conflict)]
    [InlineData("busy", Failure.Conflict)]
    [InlineData("missing", Failure.Missing)]
    public async Task ProtectedNonemptyOrMissingNamespaceCannotBeRemoved(string ns, Failure expected)
    {
        var service = new ConsoleService(_store);
        await _store.PutSpace(new("public", ""));
        await _store.PutSpace(new("busy", ""));
        _store.Versions[new("busy", "shop", "theme")] = new("busy", "shop", "theme", "text", "blue", 1, 1, "");

        var error = await Assert.ThrowsAsync<Fault>(() =>
            service.SetSpace(Scope, new(ns, ""), remove: true, default));

        Assert.Equal(expected, error.Kind);
        Assert.True(_store.Namespaces.ContainsKey("public"));
        Assert.True(_store.Namespaces.ContainsKey("busy"));
        Assert.Empty(_store.AuditLog);
    }

    [Fact]
    public async Task EmptyNamespaceCanBeCreatedEditedAndRemovedWithDistinctAuditEvents()
    {
        var service = new ConsoleService(_store);
        var space = new Space("team", "initial");

        await service.SetSpace(Scope, space, false, default);
        await service.SetSpace(Scope, space with { Description = "edited" }, false, default);
        await service.SetSpace(Scope, space, true, default);

        Assert.Empty(_store.Namespaces);
        Assert.Equal(new[] { "namespace.create", "namespace.update", "namespace.delete" },
            _store.AuditLog.Select(e => e.Action));
    }
}
