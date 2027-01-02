using Orbit.Application.Abstractions;
using Orbit.Domain.Common;

namespace Orbit.Application.Runtime;

/// <summary>保存运行中修改的设置。各节点在下一次续约时取得并生效，重启后仍然有效。</summary>
public sealed class RuntimeControl(IOrbitStore store)
{
    // 与节点续约使用同一把集群锁，避免同时修改时修订号重复。
    private const string ClusterGuard = "";

    /// <summary>查询全部设置。</summary>
    public Task<RuntimeOverview> Get(UserScope scope, CancellationToken cancel) => store.Read(scope.ClusterId, async db =>
    {
        var records = await db.RuntimeRecords();
        var members = (await db.Nodes()).ToDictionary(node => node.NodeId);
        // 灾备切换后，原来节点的设置仍然保留，也要能看到并清除。
        var names = members.Keys.Union(records.Select(record => record.NodeId)).Where(id => id != RuntimeRecord.Cluster);
        return new RuntimeOverview(records.Find(record => record.NodeId == RuntimeRecord.Cluster), [.. names.Order(StringComparer.Ordinal).Select(id =>
        {
            var online = members.GetValueOrDefault(id) is { } node && node.Alive(db.Now);
            return new RuntimeNode(id, online, online && members[id].SettingsRevision is { } applied
                ? applied >= RuntimeOrder.Latest(records, id) : null, records.Find(record => record.NodeId == id));
        })]);
    }, cancel);

    /// <summary>整体替换集群或单个节点的设置。</summary>
    /// <param name="scope">目标集群和操作人。</param>
    /// <param name="nodeId">节点标识，为空表示整个集群。</param>
    /// <param name="settings">新的设置，没有填写的项恢复为启动时的设置。</param>
    /// <param name="logMinutes">日志级别保持的分钟数，为空表示一直有效。</param>
    /// <param name="cancel">随请求取消。</param>
    public Task<RuntimeRecord> Save(UserScope scope, string? nodeId, RuntimeSettings settings, int? logMinutes, CancellationToken cancel)
    {
        settings = settings.Check();
        if (logMinutes is < 1 or > 1440) throw Fault.Invalid("logMinutes 须为 1 到 1440。");
        if (logMinutes is not null && settings.LogLevels is null) throw Fault.Invalid("设置 logMinutes 时须同时设置 logLevels。");
        return Write(scope, nodeId, now => settings with { LogsUntil = logMinutes is { } minutes ? now + minutes * 60_000L : null },
            "runtime.change", cancel);
    }

    /// <summary>恢复启动时的设置。</summary>
    public Task Reset(UserScope scope, string? nodeId, CancellationToken cancel) =>
        Write(scope, nodeId, _ => RuntimeSettings.Empty, "runtime.reset", cancel);

    private Task<RuntimeRecord> Write(UserScope scope, string? nodeId, Func<long, RuntimeSettings> settings, string action, CancellationToken cancel) =>
        store.Write(scope.ClusterId, ClusterGuard, async db =>
        {
            var records = await db.RuntimeRecords();
            var id = nodeId ?? RuntimeRecord.Cluster;
            if (nodeId is not null && await db.Node(nodeId) is null && records.TrueForAll(record => record.NodeId != nodeId))
                throw new Fault(ErrorCode.NodeNotFound, "节点不存在。");
            var revision = Math.Max(db.Now, records.Select(record => record.Revision).DefaultIfEmpty(0).Max() + 1);
            var record = new RuntimeRecord(id, settings(db.Now), revision, db.Now, scope.Actor);
            await db.SaveRuntimeRecord(record);
            await db.Audit("public", action, nodeId ?? "*", scope.Actor);
            return record;
        }, cancel);
}
