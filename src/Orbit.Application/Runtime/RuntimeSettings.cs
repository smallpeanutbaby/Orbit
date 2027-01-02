using System.Text.RegularExpressions;
using Orbit.Application.Operations;
using Orbit.Domain.Common;

namespace Orbit.Application.Runtime;

/// <summary>运行中修改的设置。为空的项沿用节点启动时的设置。</summary>
public sealed partial record RuntimeSettings
{
    /// <summary>没有修改任何设置。</summary>
    public static readonly RuntimeSettings Empty = new();

    // Trace 级别可能写出框架收到的原始数据，只能在启动设置中使用。
    private static readonly string[] Levels = ["Debug", "Information", "Warning", "Error"];

    /// <summary>日志类别及级别，Default 表示全部类别，Orbit 表示本程序。</summary>
    public IReadOnlyDictionary<string, string>? LogLevels { get; init; }

    /// <summary>日志级别的截止时间，到期后恢复为启动时的设置。为空表示一直有效。</summary>
    public long? LogsUntil { get; init; }

    /// <summary>流量上限，整体替换启动时的上限。</summary>
    public TrafficLimits? Limits { get; init; }

    /// <summary>实例的连接断开后等待多久移除，零表示不提前移除。</summary>
    public int? DisconnectGraceMs { get; init; }

    /// <summary>是否检查持久实例的健康状态。只能暂停，不能开启启动时没有设置的检查。</summary>
    public bool? HealthChecks { get; init; }

    /// <summary>读取时是否使用内存。只能暂停，不能开启启动时关闭的功能。</summary>
    public bool? ReadCache { get; init; }

    /// <summary>检查取值并统一日志级别的写法。</summary>
    /// <exception cref="Fault">取值不符合要求。</exception>
    public RuntimeSettings Check()
    {
        Limits?.Check();
        if (DisconnectGraceMs is not (null or 0 or >= 1000 and <= 60_000))
            throw Fault.Invalid("disconnectGraceMs 须为 1000 到 60000，或者为 0 表示不提前移除。");
        if (LogLevels is not { Count: > 0 }) return this with { LogLevels = null, LogsUntil = null };
        if (LogLevels.Count > 50 || LogLevels.Keys.Any(name => !Category().IsMatch(name)))
            throw Fault.Invalid("logLevels 最多 50 个类别，类别名称只能包含字母、数字、点和下划线，最长 200 字符。");
        return this with
        {
            LogLevels = LogLevels.ToDictionary(item => item.Key, item => Array.Find(Levels, level =>
                    level.Equals(item.Value, StringComparison.OrdinalIgnoreCase))
                ?? throw Fault.Invalid("日志级别须为 Debug、Information、Warning 或 Error。"))
        };
    }

    /// <summary>合并集群和单个节点的设置，相同的项以节点的为准。已到期的日志级别不再包含在内。</summary>
    public static RuntimeSettings Merge(RuntimeSettings cluster, RuntimeSettings node, long now)
    {
        var logs = new Dictionary<string, string>();
        foreach (var source in new[] { cluster, node })
            if (source.LogLevels is { } levels && !(source.LogsUntil <= now))
                foreach (var (name, level) in levels) logs[name] = level;
        return new()
        {
            LogLevels = logs.Count == 0 ? null : logs,
            Limits = node.Limits ?? cluster.Limits,
            DisconnectGraceMs = node.DisconnectGraceMs ?? cluster.DisconnectGraceMs,
            HealthChecks = node.HealthChecks ?? cluster.HealthChecks,
            ReadCache = node.ReadCache ?? cluster.ReadCache
        };
    }

    /// <summary>写入日志的说明，没有修改任何设置时为空串。</summary>
    public string Describe()
    {
        var parts = new List<string>();
        if (LogLevels is not null) parts.Add("日志 " + string.Join('、', LogLevels.OrderBy(item => item.Key).Select(item => $"{item.Key}={item.Value}")));
        if (Limits is not null) parts.Add("流量上限 " + Limits.Mode);
        if (DisconnectGraceMs is { } grace) parts.Add(grace == 0 ? "断线后不提前移除实例" : $"断线 {grace} 毫秒后移除实例");
        if (HealthChecks == false) parts.Add("暂停健康检查");
        if (ReadCache == false) parts.Add("暂停使用读取内存");
        return string.Join('，', parts);
    }

    [GeneratedRegex(@"^[A-Za-z0-9_.]{1,200}\z")]
    private static partial Regex Category();
}
