using Orbit.Application.Abstractions;
using Orbit.Application.Clusters;
using Orbit.Application.Operations;
using Orbit.Application.Runtime;
using Orbit.Domain.Common;
using Orbit.Domain.Naming;
using Orbit.UnitTests.Support;

namespace Orbit.UnitTests.Application.Runtime;

/// <summary>检查运行设置的取值、合并、到期和生效情况。</summary>
public sealed class RuntimeControlTests
{
    private static readonly UserScope Admin = new("alpha", "admin");
    private readonly TestStore _store = new();
    private readonly RuntimeControl _control;
    private readonly ClusterManager _node;

    public RuntimeControlTests()
    {
        _control = new(_store);
        _node = new(_store, new("alpha", "one", "http://one", "0.0.7", "PostgreSQL", false, new LeasePolicy(15_000, 30_000), 2000, 10_000));
    }

    /// <summary>节点的设置优先，没有填写的项沿用集群设置。节点上报修订号后显示为已生效。</summary>
    [Fact]
    public async Task NodeSettingsOverrideTheCluster()
    {
        await _node.Join(null, default);
        Assert.Equal(new(RuntimeSettings.Empty, 0), await _node.Runtime(default));

        var limits = new TrafficLimits { Mode = TrafficMode.Enforce, ReadsPerSecond = 5 };
        var cluster = await _control.Save(Admin, null, new()
        {
            LogLevels = new Dictionary<string, string> { ["Orbit"] = "warning", ["Npgsql"] = "Debug" }, Limits = limits, DisconnectGraceMs = 0, ReadCache = false
        }, null, default);
        var own = await _control.Save(Admin, "one", new()
        {
            LogLevels = new Dictionary<string, string> { ["Orbit"] = "Debug" }, DisconnectGraceMs = 5000, HealthChecks = false
        }, null, default);
        // 两次修改的时间相同，修订号仍然递增。
        Assert.True(own.Revision > cluster.Revision);

        var order = (await _node.Renew(false, 0, 0, default))!.Runtime;
        Assert.Equal(own.Revision, order.Revision);
        Assert.Equal([("Npgsql", "Debug"), ("Orbit", "Debug")], order.Settings.LogLevels!.Select(item => (item.Key, item.Value)).Order());
        Assert.Equal((limits, 5000, false, false), (order.Settings.Limits!, order.Settings.DisconnectGraceMs, order.Settings.HealthChecks, order.Settings.ReadCache));
        Assert.Equal("日志 Npgsql=Debug、Orbit=Debug，流量上限 Enforce，断线 5000 毫秒后移除实例，暂停健康检查，暂停使用读取内存", order.Settings.Describe());

        Assert.False(Assert.Single((await _control.Get(Admin, default)).Nodes).Applied);
        await _node.Renew(false, 0, order.Revision, default);
        Assert.True(Assert.Single((await _control.Get(Admin, default)).Nodes).Applied);

        // 恢复后修订号继续增加，节点据此知道需要恢复。
        await _control.Reset(Admin, "one", default);
        await _control.Reset(Admin, null, default);
        order = await _node.Runtime(default);
        Assert.Equal(RuntimeSettings.Empty, order.Settings);
        Assert.True(order.Revision > own.Revision);
        Assert.Equal([("runtime.change", "*"), ("runtime.change", "one"), ("runtime.reset", "one"), ("runtime.reset", "*")],
            _store.AuditLog.Select(item => (item.Action, item.Target)));
    }

    /// <summary>日志级别到期后自动恢复，其他设置不受影响。</summary>
    [Fact]
    public async Task LogLevelsExpire()
    {
        await _node.Join(null, default);
        await _control.Save(Admin, null, new() { LogLevels = new Dictionary<string, string> { ["Default"] = "Debug" }, ReadCache = false }, 10, default);
        _store.Now += 10 * 60_000 - 1;
        Assert.NotNull((await _node.Runtime(default)).Settings.LogLevels);
        _store.Now += 1;
        Assert.Equal(new() { ReadCache = false }, (await _node.Runtime(default)).Settings);
    }

    /// <summary>离线或版本过旧的节点不显示是否生效。退役节点时一并清除它的设置，不存在的节点不能设置。</summary>
    [Fact]
    public async Task ShowsOnlyWhatIsKnown()
    {
        await _node.Join(null, default);
        var member = _store.Members["one"];
        await _store.SaveNode(member with { NodeId = "old", SettingsRevision = null });
        await _store.SaveNode(member with { NodeId = "stopped", LastSeen = 0, SettingsRevision = 9 });
        await _control.Save(Admin, "stopped", new() { ReadCache = false }, null, default);
        await _control.Save(Admin, "one", new() { ReadCache = false }, null, default);
        Assert.Equal([("old", true, null), ("one", true, false), ("stopped", false, null)],
            (await _control.Get(Admin, default)).Nodes.Select(node => (node.NodeId, node.Online, node.Applied)));
        await _node.Retire(Admin, "stopped", default);
        Assert.Equal(["old", "one"], (await _control.Get(Admin, default)).Nodes.Select(node => node.NodeId));

        var fault = await Assert.ThrowsAsync<Fault>(() => _control.Save(Admin, "stopped", new() { ReadCache = false }, null, default));
        Assert.Equal(ErrorCode.NodeNotFound, fault.Code);
    }

    /// <summary>错误的取值在保存之前拒绝，不会影响正在运行的节点。</summary>
    [Fact]
    public async Task RejectsInvalidValues()
    {
        static RuntimeSettings Logs(string name, string level) => new() { LogLevels = new Dictionary<string, string> { [name] = level } };
        (RuntimeSettings Settings, int? Minutes, string Reason)[] cases =
        [
            (Logs("Orbit", "Trace"), null, "日志级别"), (Logs("Orbit", ""), null, "日志级别"), (Logs("Orbit:Console", "Debug"), null, "类别"),
            (Logs("", "Debug"), null, "类别"), (Logs("Orbit\n", "Debug"), null, "类别"), (Logs("Orbit", "Debug"), 0, "logMinutes"), (Logs("Orbit", "Debug"), 1441, "logMinutes"),
            (new(), 5, "logLevels"), (new() { DisconnectGraceMs = 999 }, null, "disconnectGraceMs"), (new() { DisconnectGraceMs = -1 }, null, "disconnectGraceMs"),
            (new() { Limits = new() { Mode = TrafficMode.Enforce, Connections = -1 } }, null, "上限"), (new() { Limits = new() { Mode = (TrafficMode)7 } }, null, "限流方式")
        ];
        foreach (var (settings, minutes, reason) in cases)
            Assert.Contains(reason, (await Assert.ThrowsAsync<Fault>(() => _control.Save(Admin, null, settings, minutes, default))).Message);
        Assert.Empty(_store.RuntimeSettings);
    }
}
