using System.Net;
using Orbit.Client.Http;

namespace Orbit.Client.Services;

/// <summary>管理一个临时实例的心跳、断线恢复和注销。使用 await using 保证退出时等待后台任务结束。</summary>
public sealed class ServiceRegistration : IAsyncDisposable
{
    internal const string OwnerKey = "orbit.registration";
    private const int DisputeDelay = 500;
    private readonly ServiceClient _services;
    private readonly InstanceKey _key;
    private readonly InstanceSettings _settings;
    private readonly CancellationTokenSource _stop;
    private readonly Lazy<Task> _dispose;
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly RegistrationLink? _link;
    private readonly Task _linking = Task.CompletedTask;
    private ServiceInstance _current;
    private string? _generation;

    /// <summary>最近一次注册或冲突核对时的实例。普通心跳不会修改该快照。</summary>
    public ServiceInstance Current => Volatile.Read(ref _current);

    /// <summary>取消后正常完成。限流和服务端临时错误会退避重试，权限、并发冲突或协议错误会终止续约并通过此任务报告。</summary>
    public Task Completion { get; }

    internal ServiceRegistration(ServiceClient services, InstanceKey key, InstanceSettings settings,
        ServiceInstance initial, bool connected, CancellationToken ct)
    {
        _services = services;
        _key = key;
        _settings = settings;
        _current = initial;
        _generation = IssuedGeneration(initial);
        _stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _dispose = new(StopAsync);
        Completion = RunAsync(_stop.Token);
        if (!connected) return;
        _link = new((generation, opened, token) => services.HoldAsync(key, generation, opened, token), Wake, services.PreferNext);
        _linking = LinkAsync(_link);
    }

    // 续约停止后不再保持连接，否则注册中心会一直等到租约过期。
    private async Task LinkAsync(RegistrationLink link)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        var linking = link.RunAsync(() => Volatile.Read(ref _generation), stop.Token);
        await Completion.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await stop.CancelAsync().ConfigureAwait(false);
        await linking.ConfigureAwait(false);
    }

    /// <summary>设置 RemoveOnDisconnect 后，代表实例的连接目前是否正常。没有连接时实例按租约过期。</summary>
    public bool IsConnected => _link?.IsConnected == true;

    /// <summary>设置 RemoveOnDisconnect 后，最近一次连接失败的原因。连接正常时为空。</summary>
    public Exception? ConnectionError => _link?.Error;

    private void Wake()
    {
        try { _wake.Release(); }
        catch (SemaphoreFullException) { }
    }

    // 旧服务端原样回显请求值，无法保证删除后重建会换代。此时维持遇到冲突立即停止的行为。
    // 从注册响应中单独留存代次，不依赖调用方可访问的 Current.Metadata 字典。
    private string? IssuedGeneration(ServiceInstance instance)
    {
        var value = instance.Metadata.GetValueOrDefault(OwnerKey);
        return instance.Ephemeral && Guid.TryParseExact(value, "N", out _) &&
            value != _settings.Metadata?[OwnerKey] ? value : null;
    }

    // 仅在写入冲突后核对原注册代次。下一次写入仍携带最新 StateTag，防止核对和写入之间被接管。
    private async Task<bool> RefreshOwnedStateAsync(CancellationToken ct)
    {
        if (await ReadOwnedAsync(ct).ConfigureAwait(false) is not { } latest || latest.StateTag == Current.StateTag) return false;
        Volatile.Write(ref _current, latest);
        return true;
    }

    // 收到 404 之后又因地址已占用而不能注册，多半是回答 404 的节点登记落后。仍是自己的注册时继续续约，刚好过期时也由下一次续约决定。
    private async Task<bool> IsStillOwnedAsync(CancellationToken ct)
    {
        if (_generation is null) return false;
        try
        {
            if (await ReadOwnedAsync(ct).ConfigureAwait(false) is not { } latest) return false;
            Volatile.Write(ref _current, latest);
            return true;
        }
        catch (OrbitException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return true; }
    }

    // 地址属于其他注册时返回空。
    private async Task<ServiceInstance?> ReadOwnedAsync(CancellationToken ct)
    {
        if (_generation is null) return null;
        var latest = await _services.GetAsync(_key, ct).ConfigureAwait(false);
        var current = Current;
        return !latest.Ephemeral || latest.Metadata.GetValueOrDefault(OwnerKey) != _generation ||
            latest.NamespaceId != current.NamespaceId || latest.Group != current.Group || latest.Service != current.Service ||
            latest.Zone != current.Zone || latest.Ip != current.Ip || latest.Port != current.Port ||
            string.IsNullOrEmpty(latest.StateTag) ? null : latest;
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var delay = 0;
        var retry = 250;
        // 租约较短时，恢复后也要赶在失联之前续约，因此重试间隔不超过正常的续约间隔。
        var longest = 5000;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await _wake.WaitAsync(delay, ct).ConfigureAwait(false);
                try
                {
                    delay = await RenewAsync(ct).ConfigureAwait(false);
                    retry = 250;
                    longest = Math.Clamp(delay, 1000, 5000);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && OrbitTransport.IsRetryable(ex))
                {
                    // 传输层只为网络故障和限流切换节点。节点持续返回 500 时，下一轮改用其他入口。
                    if (!OrbitTransport.IsTransient(ex)) _services.PreferNext();
                    // 即使重注册的响应丢失，也先用同一状态尝试续约，禁止直接重发创建请求。
                    delay = Random.Shared.Next(retry / 2, retry + 1);
                    retry = Math.Min(retry * 2, longest);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private async Task<int> RenewAsync(CancellationToken ct)
    {
        try
        {
            return await _services.RenewAsync(_key, Current.StateTag, ct).ConfigureAwait(false);
        }
        catch (OrbitException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            // 仅在服务端确认租约缺失后重建。若已由其他进程占用，409 必须结束托管。
            ServiceInstance next;
            try { next = await _services.RegisterAsync(_key, _settings, ct).ConfigureAwait(false); }
            catch (OrbitException conflict) when (conflict.StatusCode == HttpStatusCode.Conflict)
            {
                if (!await IsStillOwnedAsync(ct).ConfigureAwait(false)) throw;
                return DisputeDelay;
            }
            Volatile.Write(ref _generation, IssuedGeneration(next));
            Volatile.Write(ref _current, next);
            _link?.Restart();
            return 100;
        }
        catch (OrbitException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
        {
            if (!await RefreshOwnedStateAsync(ct).ConfigureAwait(false)) throw;
            // 同代次的运维修改不应被客户端覆盖。尽快带更新后的标记续约，无须重新注册。
            return 50;
        }
    }

    /// <summary>停止续约并按最近的状态标记注销，最多给注销请求 5 秒。并发释放只清理一次。</summary>
    public ValueTask DisposeAsync() => new(_dispose.Value);

    private async Task StopAsync()
    {
        try
        {
            await _stop.CancelAsync().ConfigureAwait(false);
            await Completion.ConfigureAwait(false);
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            for (var attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    await _services.UnregisterAsync(_key, Current.StateTag, limit.Token).ConfigureAwait(false);
                    break;
                }
                catch (OrbitException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
                {
                    // 退出前可能刚被调权。只允许对持有的代次再尝试一次条件注销。
                    if (attempt != 0 || !await RefreshOwnedStateAsync(limit.Token).ConfigureAwait(false)) break;
                }
            }
        }
        catch (OrbitException ex) when (ex.StatusCode == HttpStatusCode.NotFound && Completion.IsCompletedSuccessfully)
        {
            // 条件注销或冲突核对时实例已经过期。
        }
        finally
        {
            await _linking.ConfigureAwait(false);
            _stop.Dispose();
        }
    }
}
