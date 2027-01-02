using Orbit.Application.Clusters;
using Orbit.Application.Naming;
using Orbit.Application.Operations;
using Orbit.Domain.Naming;

namespace Orbit.Hosting;

/// <summary>每个已配置的持久端点独立采样。探测期间不持有事务，写回时由注册用例再次校验。</summary>
internal sealed class ProbeWorker(ProbeTarget[] targets, Deployment server, Registry registry, RuntimeMetrics metrics)
    : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(targets.Select((t, i) => Monitor(t, i, stoppingToken)));

    private async Task Monitor(ProbeTarget target, int index, CancellationToken cancel)
    {
        var window = new HealthWindow();
        long? registration = null;
        var alert = $"health.{index}";
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(target.IntervalMs));
        while (await timer.WaitForNextTickAsync(cancel))
        {
            try
            {
                var host = await registry.Get(new(server.ClusterId, "system:health"), target.Key, cancel);
                if (host.Ephemeral || !host.Enabled)
                {
                    registration = null;
                    metrics.Alert(alert, null);
                    continue;
                }
                if (registration != host.LastBeat) window = new();
                registration = host.LastBeat;
                var problem = await Check(target, cancel);
                metrics.Count(problem is null ? "probe_success" : "probe_failure");
                if (window.Observe(problem is null, target.Successes, target.Failures) is not { } healthy) continue;
                if (healthy != host.Healthy) await registry.RecordHealth(server.ClusterId, host, healthy, cancel);
                metrics.Alert(alert, healthy ? null : $"持久实例探活失败 · {host.ServiceName} {host.Ip}:{host.Port} · {problem}");
            }
            catch (Fault fault) when (fault.Kind == Failure.Missing)
            {
                registration = null;
                metrics.Alert(alert, null);
            }
            catch (Exception) when (!cancel.IsCancellationRequested)
            {
                registration = null;
                metrics.Alert(alert, "无法读取或写回探活状态");
            }
        }
    }

    private static async Task<string?> Check(ProbeTarget target, CancellationToken cancel)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(target.TimeoutMs);
        try { return await target.Probe.Check(timeout.Token); }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested) { return "超时"; }
    }
}
