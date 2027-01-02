using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orbit.Client;
using Orbit.Client.Services;

namespace Orbit.Extensions.Registration;

/// <summary>按宿主生命周期注册一个临时实例。只在端口可用期间对外公布地址。</summary>
internal sealed class RegistrationWorker(OrbitClient client, IReadOnlyList<Uri> endpoints, InstanceKey key,
    InstanceSettings? settings, ILogger<RegistrationWorker> logger) : IHostedLifecycleService
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);
    // 覆盖服务端默认的 30 秒租期。租期更长时由外层循环继续等待。
    private static readonly TimeSpan TakeoverTimeout = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan ConnectionCheckInterval = TimeSpan.FromSeconds(30);
    private readonly CancellationTokenSource _stop = new();
    private Task _run = Task.CompletedTask;

    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>所有托管服务均已启动，Kestrel 已开始监听。</summary>
    public Task StartedAsync(CancellationToken cancellationToken)
    {
        _run = RunAsync(_stop.Token);
        return Task.CompletedTask;
    }

    /// <summary>先于其他托管服务停止，注销完成后 Kestrel 才关闭端口。</summary>
    public async Task StoppingAsync(CancellationToken cancellationToken)
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        await _run.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private async Task RunAsync(CancellationToken ct)
    {
        for (var attempt = 0; !ct.IsCancellationRequested; attempt++)
        {
            try
            {
                var target = key.Ip.Length != 0 ? key : key with
                {
                    Ip = await LocalAddressAsync(endpoints[attempt % endpoints.Count], ct).ConfigureAwait(false)
                };
                // 上次异常退出留下的租约到期后再注册，不会覆盖仍在续约的进程。
                await using var lease = await client.Services.MaintainAsync(target, settings, TakeoverTimeout, ct)
                    .ConfigureAwait(false);
                logger.LogInformation("已注册服务 {Service}，地址 {Ip}:{Port}", target.Service, target.Ip, target.Port);
                if (settings?.RemoveOnDisconnect == true) await WatchConnectionAsync(lease, ct).ConfigureAwait(false);
                await lease.Completion.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                // 权限错误或地址仍被占用时稍后重试。响应详情不写入日志。
                logger.LogWarning("服务 {Service} 的注册中断，错误类型 {Error}，状态码 {Status}，错误码 {Code}",
                    key.Service, ex.GetType().Name, (int?)(ex as HttpRequestException)?.StatusCode,
                    (ex as OrbitException)?.Code);
            }
            await Task.Delay(RetryDelay, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    // 连接建立不起来时服务照常运行，只是退出后要等租约过期，因此只提示一次。
    private async Task WatchConnectionAsync(ServiceRegistration lease, CancellationToken ct)
    {
        for (var reported = false; !reported;)
        {
            var check = Task.Delay(ConnectionCheckInterval, ct);
            if (await Task.WhenAny(lease.Completion, check).ConfigureAwait(false) != check || ct.IsCancellationRequested) return;
            if (lease.IsConnected || lease.ConnectionError is not { } error) continue;
            logger.LogWarning("服务 {Service} 无法保持代表实例的连接，进程崩溃后要等租约过期才会移除。错误类型 {Error}，状态码 {Status}",
                key.Service, error.GetType().Name, (int?)(error as HttpRequestException)?.StatusCode);
            reported = true;
        }
    }

    // UDP 的连接操作只查询本机路由表，不会发出数据包。
    private static async Task<string> LocalAddressAsync(Uri registry, CancellationToken ct)
    {
        using var socket = new Socket(SocketType.Dgram, ProtocolType.Udp);
        await socket.ConnectAsync(registry.IdnHost, registry.Port, ct).ConfigureAwait(false);
        var address = ((IPEndPoint)socket.LocalEndPoint!).Address;
        return (address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).ToString();
    }
}
