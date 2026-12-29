using Orbit.Application.Abstractions;
using Orbit.Application.Naming;
using Orbit.Domain.Common;
using Orbit.Domain.Naming;
using Orbit.UnitTests.Support;

namespace Orbit.UnitTests.Application.Naming;

/// <summary>校验编辑表单使用的实例状态标记，区分真实的管理操作与高频续约。</summary>
public sealed class InstanceConcurrencyTests
{
    private static readonly UserScope Scope = new("alpha", "writer");
    private static readonly InstanceKey Key = new(new("stage", "api", "orders"), "east", "127.0.0.1", 8080);
    private static readonly InstancePatch Defaults = new(1, true, true, true, new() { ["b"] = "x", ["a"] = "y" });

    /// <summary>心跳带来的时间和临时健康状态变化不会使编辑令牌失效，元数据顺序无关。</summary>
    [Fact]
    public void TemporaryHealthAndMetadataOrderingAreIgnored()
    {
        var current = Instance.Apply(Key, null, Defaults, 0);
        var other = current with { Healthy = false, LastBeat = 42, Metadata = new() { ["a"] = "y", ["b"] = "x" } };
        Assert.Equal(current.StateTag, other.StateTag);
    }

    /// <summary>覆盖每个可编辑字段以及实例身份。持久实例的健康由管理员维护，必须参与比较。</summary>
    [Fact]
    public void PersistentStateAndIdentityAreCompared()
    {
        var current = Instance.Apply(Key, null, Defaults with { Ephemeral = false }, 0);
        Instance[] changed =
        [
            current with { Enabled = false },
            current with { Weight = 0 },
            current with { Ephemeral = true },
            current with { Healthy = false },
            current with { Metadata = [] },
            current with { Port = 9090 }
        ];
        Assert.All(changed, item => Assert.NotEqual(current.StateTag, item.StateTag));
    }

    /// <summary>第二份旧表单不能覆盖新权重或注销实例，也不能追加成功审计。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StaleWriteDoesNotMutateStateOrAudit(bool delete)
    {
        var store = new TestStore();
        var registry = new Registry(store);
        var original = Instance.Apply(Key, null, Defaults, store.Now);
        store.Instances[Key] = original;
        await registry.Register(Scope, Key, Defaults with { Weight = 5 }, true, default, original.StateTag);

        var error = await Assert.ThrowsAsync<Fault>(async () =>
        {
            if (delete) await registry.Remove(Scope, Key, default, original.StateTag);
            else await registry.Register(Scope, Key, Defaults, true, default, original.StateTag);
        });

        Assert.Equal(Failure.Conflict, error.Kind);
        Assert.Equal(5, store.Instances[Key].Weight);
        Assert.Single(store.AuditLog);
    }
}
