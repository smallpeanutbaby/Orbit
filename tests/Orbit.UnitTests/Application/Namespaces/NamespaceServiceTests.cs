using Orbit.Application.Abstractions;
using Orbit.Application.Namespaces;
using Orbit.Domain.Common;
using Orbit.Domain.Namespaces;
using Orbit.UnitTests.Support;

namespace Orbit.UnitTests.Application.Namespaces;

/// <summary>验证命名空间管理规则与成功操作的审计顺序。</summary>
public sealed class NamespaceServiceTests
{
    private static readonly UserScope Scope = new("alpha", "admin");
    private readonly TestStore _store = new();

    /// <summary>默认空间和非空空间返回冲突，缺失空间返回未找到。失败请求不能删除已有空间或写入审计。</summary>
    [Theory]
    [InlineData("public", Failure.Conflict)]
    [InlineData("busy", Failure.Conflict)]
    [InlineData("missing", Failure.Missing)]
    public async Task ProtectedNonemptyOrMissingNamespaceCannotBeRemoved(string ns, Failure expected)
    {
        var service = new NamespaceService(_store);
        await _store.PutSpace(new("public", ""));
        await _store.PutSpace(new("busy", ""));
        _store.Versions[new("busy", "shop", "theme")] = new("busy", "shop", "theme", "text", "blue", 1, 1);

        var error = await Assert.ThrowsAsync<Fault>(() =>
            service.SetSpace(Scope, new(ns, ""), remove: true, default));

        Assert.Equal(expected, error.Kind);
        Assert.True(_store.Namespaces.ContainsKey("public"));
        Assert.True(_store.Namespaces.ContainsKey("busy"));
        Assert.Empty(_store.AuditLog);
    }

    /// <summary>编辑描述与创建空间共用一个入口，审计必须区分两者并保留随后删除的事件。</summary>
    [Fact]
    public async Task EmptyNamespaceCanBeCreatedEditedAndRemovedWithDistinctAuditEvents()
    {
        var service = new NamespaceService(_store);
        var space = new Space("team", "initial");

        await service.SetSpace(Scope, space, false, default);
        await service.SetSpace(Scope, space with { Description = "edited" }, false, default);
        await service.SetSpace(Scope, space, true, default);

        Assert.Empty(_store.Namespaces);
        Assert.Equal(new[] { "namespace.create", "namespace.update", "namespace.delete" },
            _store.AuditLog.Select(e => e.Action));
    }
}
