using Orbit.Application.Operations;
using Orbit.Application.Outage;

namespace Orbit.Hosting;

/// <summary>维护内存中的服务登记。数据库中断时负责联系其他节点，恢复后写回，并各记录一次日志。</summary>
internal sealed class RegistryWorker(RegistryOutage outage, RuntimeMetrics metrics, ILogger<RegistryWorker> log) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);
    private RegistryStatus? _last;
    private bool _failing;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await outage.RunRoundAsync(stoppingToken);
                _failing = false;
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                if (!_failing) log.LogWarning("无法核对内存中的服务登记，将在下一轮重试。类型 {Error}，原因 {Reason}", error.GetType().Name, error.Message);
                _failing = true;
            }
            catch (Exception) { return; }
            Report(outage.Status());
            await outage.WaitAsync(Interval, stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private void Report(RegistryStatus status)
    {
        var last = _last;
        _last = status;
        if (status.IsServing && last?.IsServing != true)
            log.LogWarning("数据库暂不可用，开始用内存登记临时实例，共 {Count} 个实例。", status.Instances);
        else if (status is { IsDown: true, IsServing: false } && (last is not { IsDown: true } || last.Obstacle != status.Obstacle))
            log.LogWarning("数据库暂不可用，也不能使用内存登记，原因是{Reason}。", status.Obstacle);
        else if (!status.IsDown && last?.IsDown == true)
            log.LogInformation("数据库已恢复，中断期间的实例变更已经写回。");
        if (status.Rejected > (last?.Rejected ?? 0))
            log.LogError("有 {Count} 项中断期间的实例变更无法写回数据库，应用会在下次心跳时重新注册。", status.Rejected - (last?.Rejected ?? 0));
        metrics.Alert("registry", !status.IsDown ? null : status.IsServing
            ? "数据库暂不可用，临时实例登记在内存中" : "数据库暂不可用，服务查询和注册已停止");

        foreach (var peer in status.Unreachable)
            if (last?.Unreachable.Any(known => known.NodeId == peer.NodeId) != true)
                log.LogWarning("无法直接访问节点 {NodeId}，地址 {Address}，原因 {Reason}", peer.NodeId, peer.Address, peer.Reason);
        metrics.Alert("peers", status.Unreachable.Count == 0 ? null
            : "无法直接访问部分节点，数据库中断时可能不能继续注册。请检查 Orbit__PeerAddress");
    }

    /// <summary>先告诉其他节点，它们之后不再等待本节点。</summary>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        await outage.LeaveAsync(cancellationToken);
    }
}
