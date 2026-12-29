using System.Net;
using Orbit.Client;
using Orbit.Client.Services;

namespace DemoClient;

/// <summary>演示临时实例从首次注册、周期续约到按状态注销的生命周期。</summary>
internal sealed class DemoRegistration(OrbitClient client, string namespaceId)
{
    // 示例仅提交业务地址，不在演示端口启动实际业务进程。
    private readonly InstanceKey _key = new("demo-orders", "127.0.0.1", 18080, namespaceId);
    private string? _state;

    /// <summary>先用可切换节点的只读检查选定地址，再向该节点发送一次注册请求。</summary>
    internal async Task RegisterAsync()
    {
        // 节点在检查成功后也可能失效。注册失败时不会直接重发写请求。
        await client.GetAsync("/health");
        var host = await client.Services.RegisterAsync(_key, new(Ephemeral: true));
        _state = host.StateTag;
        Console.WriteLine($"已注册临时实例 {_key.Service} · {_key.Ip}:{_key.Port}");
    }

    /// <summary>续约后读取当前可用列表，返回服务端建议的下一次心跳间隔，单位为毫秒。</summary>
    internal async Task<int> BeatAndDiscoverAsync()
    {
        var delay = await client.Services.HeartbeatAsync(_key);
        var hosts = await client.Services.DiscoverAsync(_key.Service, _key.NamespaceId, _key.Group);
        Console.WriteLine($"{DateTime.Now:HH:mm:ss} 心跳成功，发现 {hosts.Count} 个健康实例。");
        return delay;
    }

    /// <summary>由 SDK 管理续约，并在退出或后台续约出错时停止订阅，释放租约。</summary>
    internal async Task RunManagedAsync(CancellationToken ct)
    {
        await using var registration = await client.Services.MaintainAsync(_key, ct: ct);
        Console.WriteLine($"已托管 {_key.Service}，按 Ctrl+C 退出。");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var watch = SubscribeAsync(stop.Token);
        await Task.WhenAny(registration.Completion, watch);
        await stop.CancelAsync();
        try { await watch; }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    private async Task SubscribeAsync(CancellationToken ct)
    {
        await foreach (var result in client.Services.SubscribeAsync(_key.Service, _key.NamespaceId,
            interval: TimeSpan.FromMilliseconds(500), ct: ct))
        {
            Console.WriteLine(result.IsStale ? "连接中断，等待恢复。" : $"在线列表 {result.Value.Count} 个实例。");
        }
    }

    internal async Task UnregisterAsync()
    {
        if (_state is null) return;
        try
        {
            await client.Services.UnregisterAsync(_key, expectedState: _state);
            Console.WriteLine("已注销临时实例");
        }
        catch (OrbitException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
        {
            Console.WriteLine("演示实例状态已变更，跳过注销。");
        }
    }
}
