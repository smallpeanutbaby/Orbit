using Orbit.Application.Operations;
using Orbit.Application.Runtime;

namespace Orbit.Http.Management;

/// <summary>修改运行设置的请求，整体替换原有设置。没有填写的项恢复为启动时的设置。</summary>
internal sealed record RuntimeRequest(string? NodeId = null, Dictionary<string, string>? LogLevels = null, int? LogMinutes = null,
    TrafficLimits? Limits = null, int? DisconnectGraceMs = null, bool? HealthChecks = null, bool? ReadCache = null)
{
    internal RuntimeSettings ToSettings() => new()
    {
        LogLevels = LogLevels, Limits = Limits, DisconnectGraceMs = DisconnectGraceMs, HealthChecks = HealthChecks, ReadCache = ReadCache
    };
}
