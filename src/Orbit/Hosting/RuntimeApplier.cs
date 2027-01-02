using Orbit.Application.Caching;
using Orbit.Application.Naming;
using Orbit.Application.Operations;
using Orbit.Application.Runtime;

namespace Orbit.Hosting;

/// <summary>在本节点应用运行中修改的设置，没有修改的项使用启动时的设置。</summary>
internal sealed class RuntimeApplier(ServerOptions settings, RuntimeLogLevels logs, TrafficControl traffic, DisconnectPolicy disconnect,
    ReadCache cache, ProbeWorker probes, ILogger<RuntimeApplier> log)
{
    private RuntimeSettings _current = RuntimeSettings.Empty;
    private long _revision;

    /// <summary>已经生效的修订号。</summary>
    internal long Revision => Interlocked.Read(ref _revision);

    /// <summary>应用一次续约取得的设置。内容没有变化时不重复处理，日志级别到期时修订号不变而内容有变化。</summary>
    internal void Apply(RuntimeOrder order)
    {
        var next = order.Settings;
        if (next.Describe() is var text && (text != _current.Describe() || next.Limits != _current.Limits))
        {
            logs.Replace(next.LogLevels);
            traffic.Limits = next.Limits ?? settings.Limits;
            disconnect.Grace = next.DisconnectGraceMs is { } grace ? TimeSpan.FromMilliseconds(grace) : settings.DisconnectGrace;
            cache.Paused = next.ReadCache == false;
            probes.Paused = next.HealthChecks == false;
            _current = next;
            log.LogInformation("运行设置已更新：{Settings}", text.Length == 0 ? "恢复为启动时的设置" : text);
        }
        Interlocked.Exchange(ref _revision, order.Revision);
    }
}
