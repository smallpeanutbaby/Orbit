using Orbit.Application.Abstractions;
using Orbit.Application.Naming;
using Orbit.Domain.Common;
using Orbit.Domain.Naming;
using Orbit.UnitTests.Support;

namespace Orbit.UnitTests.Application.Naming;

/// <summary>管理员的设置优先于应用提交的值，并在实例重新注册后继续有效。</summary>
public sealed class InstanceOverrideTests
{
    private static readonly UserScope App = new("alpha", "orders-app");
    private static readonly UserScope Operator = new("alpha", "ops");
    private static readonly InstanceKey Key = new(new("team", "shop", "orders"), "east", "127.0.0.1", 8080);
    private static readonly InstancePatch Own = new(5, null, null, null, new() { ["version"] = "1", ["zone"] = "a" });
    private readonly TestStore _store = new();
    private readonly Registry _registry;

    public InstanceOverrideTests() => _registry = new(_store);

    private Task<Instance> Register(InstancePatch? patch = null, bool update = false) =>
        _registry.Register(App, Key, patch ?? Own, update, default);

    private async Task<Instance?> Override(InstancePatch patch, string? state = null) =>
        Assert.Single(await _registry.Override(Operator, [new(Key, patch, state)], default));

    private async Task<Instance?> Restore() =>
        Assert.Single(await _registry.Restore(Operator, [new(Key, new(null, null, null, null, null), null)], default));

    /// <summary>注销、过期后重新注册都套用保存的设置，撤销时恢复应用最近一次提交的值。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SurvivesReregistrationUntilRestored(bool expired)
    {
        await Register();
        var covered = (await Override(new(0, false, null, null, new() { ["version"] = "x" })))!;
        Assert.Equal((0, false, "x", "a"), (covered.Weight, covered.Enabled, covered.Metadata["version"], covered.Metadata["zone"]));

        if (expired) _store.Now += _store.Lease.ExpireAfterMs;
        else await _registry.Remove(App, Key, default, null);
        var again = await Register(new(7, null, null, null, new() { ["version"] = "2" }));
        Assert.Equal((0, false, "x"), (again.Weight, again.Enabled, again.Metadata["version"]));
        Assert.DoesNotContain("zone", again.Metadata);

        var own = (await Restore())!;
        Assert.Equal((7, true, "2"), (own.Weight, own.Enabled, own.Metadata["version"]));
        Assert.Equal(own, _store.Instances[Key]);
        Assert.Empty(_store.Covers);
        Assert.Equal(["instance.override", "instance.restore"], _store.AuditLog.Where(item => item.Actor == "ops").Select(item => item.Action));
    }

    /// <summary>扩容或换机之前可以先保存设置，实例第一次注册时就生效。</summary>
    [Fact]
    public async Task AppliesToAnInstanceRegisteredLater()
    {
        Assert.Null(await Override(new(null, false, null, null, null)));
        Assert.Empty(_store.Instances);
        Assert.False((await Register()).Enabled);
        Assert.True((await Restore())!.Enabled);
    }

    /// <summary>应用自己调整设置时保留管理员的覆盖，只更新将来要恢复的值。</summary>
    [Fact]
    public async Task ApplicationUpdatesChangeOnlyItsOwnValues()
    {
        await Register();
        await Override(new(0, null, null, null, null));
        var updated = await Register(new(9, false, null, null, null), update: true);
        Assert.Equal((0, false), (updated.Weight, updated.Enabled));
        Assert.Equal((9, false), ((await Restore())!.Weight, _store.Instances[Key].Enabled));
    }

    /// <summary>再次保存时只替换填写的字段，没有填写的覆盖继续有效。</summary>
    [Fact]
    public async Task MergesRepeatedEdits()
    {
        await Register();
        await Override(new(0, null, null, null, null));
        var covered = (await Override(new(null, false, null, null, null)))!;
        Assert.Equal((0, false), (covered.Weight, covered.Enabled));
        Assert.Equal(new OwnSettings(5, true, _store.Covers[Key].Own!.Metadata), _store.Covers[Key].Own);
    }

    /// <summary>托管实例的注册代次由服务端签发，运维设置不能改动，续约也不受影响。</summary>
    [Fact]
    public async Task KeepsTheManagedRegistration()
    {
        var host = await Register(new(null, null, null, null, new() { [InstancePatch.RegistrationKey] = "new" }));
        var generation = host.Metadata[InstancePatch.RegistrationKey];
        var covered = (await Override(new(0, null, null, null, new() { ["note"] = "排空" })))!;
        Assert.Equal(generation, covered.Metadata[InstancePatch.RegistrationKey]);
        Assert.NotNull(await _registry.Renew(App, Key, default, covered.StateTag));

        var error = await Assert.ThrowsAsync<Fault>(() =>
            Override(new(null, null, null, null, new() { [InstancePatch.RegistrationKey] = "other" })));
        Assert.Equal(ErrorCode.InstanceRegistrationLocked, error.Code);
    }

    /// <summary>健康状态由心跳和探活决定，不能覆盖。空的修改和超限的元数据同样拒绝。</summary>
    [Fact]
    public async Task RejectsFieldsOwnedByTheLease()
    {
        await Register();
        foreach (var patch in new InstancePatch[]
        {
            new(null, null, true, null, null), new(null, null, null, false, null), new(null, null, null, null, null),
            new(-1, null, null, null, null), new(null, null, null, null, new() { ["big"] = new('x', 5000) })
        })
            await Assert.ThrowsAsync<Fault>(() => Override(patch));
        Assert.Empty(_store.Covers);
    }

    /// <summary>依据过期的页面修改或撤销时报告冲突。</summary>
    [Fact]
    public async Task DetectsConcurrentEdits()
    {
        var host = await Register();
        await Override(new(3, null, null, null, null), host.StateTag);
        var error = await Assert.ThrowsAsync<Fault>(() => Override(new(4, null, null, null, null), host.StateTag));
        Assert.Equal(ErrorCode.InstanceChanged, error.Code);
        Assert.Equal(3, _store.Instances[Key].Weight);
    }

    /// <summary>列表包含没有注册的地址，撤销没有设置过的实例不写入任何内容。</summary>
    [Fact]
    public async Task ListsAndSkipsUnknownAddresses()
    {
        await Register();
        Assert.Equal(5, (await Restore())!.Weight);
        Assert.DoesNotContain(_store.AuditLog, item => item.Action == "instance.restore");
        await Override(new(0, null, null, null, null));
        await _registry.Remove(App, Key, default, null);
        Assert.Equal(Key, Assert.Single(await _registry.Overrides(Operator, "team", Key.Service, default)).Key);
        Assert.Empty(await _registry.Overrides(Operator, "team", new("team", "shop", "other"), default));
    }
}
