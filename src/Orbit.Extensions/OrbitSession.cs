using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Orbit.Client;
using Orbit.Client.Overrides;
using Orbit.Extensions.Configuration;

namespace Orbit.Extensions;

/// <summary>一个宿主共用的连接。配置在容器建成前就要读取，因此先创建，再交给容器管理释放。</summary>
internal sealed class OrbitSession : IHostedService, IDisposable
{
    private readonly HttpClient _http;

    internal OrbitClient Client { get; }
    internal DeferredLogger Logger { get; } = new();
    internal OptionsProbe Probe { get; } = new();

    internal OrbitSession(OrbitOptions options)
    {
        if (options.Endpoints.Count == 0)
            throw new InvalidOperationException($"请在 {OrbitOptions.SectionName}:Endpoints 中配置至少一个 Orbit 地址。");
        // 定期重建连接以跟随 DNS 变化。重定向可能把密码带到其他主机，必须关闭。
        _http = new(options.Handler ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        })
        { Timeout = options.Timeout };
        Client = new(_http, options.Endpoints, options.Username, options.Password, options.ClusterId, options.Snapshots,
            options.ClientId, options.AppId, options.Labels)
        {
            EmptyProtection = options.EmptyProtection,
            Overrides = options.OverrideFile is { Length: > 0 } path ? new(path) { Changed = Report } : null
        };
        // 启动前已经打开开关时也要留下记录。
        if (Client.Overrides?.State is { Active: true } state) Report(state);
    }

    private void Report(OverrideState state)
    {
        if (state.Error is { } error)
            Logger.LogError("本地应急文件 {Path} 无法使用，保持原来的状态。{Reason}", Client.Overrides!.Path, error.Message);
        else if (state.Active)
            Logger.LogWarning("正在使用本地应急文件 {Path}，包含 {Services} 个服务和 {Configs} 个配置。", Client.Overrides!.Path, state.Services, state.Configs);
        else Logger.LogWarning("本地应急文件已经关闭，恢复使用 Orbit 中的内容。");
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>退出时连接会先于配置源释放，此后的断线属于预期行为，不再写入日志。</summary>
    public Task StopAsync(CancellationToken cancellationToken)
    {
        Logger.Attach(NullLogger.Instance);
        Probe.Detach();
        return Task.CompletedTask;
    }

    public void Dispose() => _http.Dispose();
}
