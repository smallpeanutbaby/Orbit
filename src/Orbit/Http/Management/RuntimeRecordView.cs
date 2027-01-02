using Orbit.Application.Operations;
using Orbit.Application.Runtime;

namespace Orbit.Http.Management;

/// <summary>一份运行设置。为空的项使用启动时的设置。</summary>
internal sealed record RuntimeRecordView(IReadOnlyDictionary<string, string>? LogLevels, long? LogsUntil, TrafficLimits? Limits,
    int? DisconnectGraceMs, bool? HealthChecks, bool? ReadCache, long Revision, long UpdatedAt, string Actor)
{
    internal static RuntimeRecordView From(RuntimeRecord record) => new(record.Settings.LogLevels, record.Settings.LogsUntil,
        record.Settings.Limits, record.Settings.DisconnectGraceMs, record.Settings.HealthChecks, record.Settings.ReadCache,
        record.Revision, record.UpdatedAt, record.Actor);
}
