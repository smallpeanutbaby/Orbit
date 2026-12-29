using Orbit.Application.Clusters;
using Orbit.Application.Naming;
using Orbit.Application.Operations;
using Orbit.Domain.Naming;

namespace Orbit.Hosting;

/// <summary>每个已配置的持久端点独立采样。探测期间不持有事务，写回时由注册用例再次校验。</summary>
internal sealed class ProbeWorker(ProbeTarget[] targets, Deployment server, Registry registry, RuntimeMetrics metrics)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var client = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseProxy = false, UseCookies = false
        }) { Timeout = Timeout.InfiniteTimeSpan };
        await Task.WhenAll(targets.Select((t, i) => Monitor(t, i, client, stoppingToken)));
    }

    private async Task Monitor(ProbeTarget target, int index, HttpClient client, CancellationToken cancel)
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
                var ok = await Healthy(client, target, cancel);
                metrics.Count(ok ? "probe_success" : "probe_failure");
                if (window.Observe(ok, target.Successes, target.Failures) is not { } healthy) continue;
                if (healthy != host.Healthy) await registry.RecordHealth(server.ClusterId, host, healthy, cancel);
                metrics.Alert(alert, healthy ? null : $"持久实例探活失败 · {host.ServiceName} {host.Ip}:{host.Port}");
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

    // 只检查响应头。禁止重定向，避免健康端点把请求转发给其他主机。
    private static async Task<bool> Healthy(HttpClient client, ProbeTarget target, CancellationToken cancel)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(target.TimeoutMs);
        try
        {
            using var response = await client.GetAsync(target.Endpoint, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            return response.IsSuccessStatusCode;
        }
        catch (HttpRequestException) { return false; }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested) { return false; }
    }
}
