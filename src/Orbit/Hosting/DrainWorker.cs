using Orbit.Application.Streaming;

namespace Orbit.Hosting;

/// <summary>收到停止信号后先迁出连接，再关闭监听端口。没有设置时长时立即中断全部连接。</summary>
internal sealed class DrainWorker(OpenStreams streams, ServerOptions settings, ILogger<DrainWorker> log) : IHostedLifecycleService
{
    /// <summary>此时端口仍在监听，续约和其他请求照常处理。</summary>
    public async Task StoppingAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (settings.DrainTime <= TimeSpan.Zero) return;
            log.LogInformation("正在停止，{Seconds} 秒内迁出 {Count} 条长连接。", settings.DrainTime.TotalSeconds, streams.Count);
            await streams.DrainAsync(settings.DrainTime, cancellationToken);
        }
        finally { streams.Stop(); }
    }

    /// <inheritdoc />
    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc />
    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc />
    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
