using System.Collections.Concurrent;
using System.Net;

namespace Orbit.Client.Services;

/// <summary>持续跟踪一个服务，并按权重选择实例。每个目标创建一个，由所有请求共用。</summary>
/// <remarks>首次选择时建立一条 SSE 订阅，之后只读内存。与 Orbit 断线时沿用最后收到的列表，读取权限被撤销时清空。</remarks>
public sealed class ServiceSelector : IDisposable
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);
    private readonly OrbitClient _client;
    private readonly OrbitServiceTarget _target;
    private readonly long _cooldownMs;
    private readonly CancellationTokenSource _stop = new();
    private readonly CancellationToken _stopping;
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentDictionary<IPEndPoint, long> _failed = new();
    private int _started;
    private volatile State _state = new(null, null);

    /// <summary>绑定服务范围。创建时不访问网络。</summary>
    /// <param name="client">由调用方管理的客户端，生命周期不能短于此对象。</param>
    /// <param name="target">服务、命名空间、分组和可用区。</param>
    /// <param name="failureCooldown">报告故障后暂时避开该实例的时长，默认 10 秒。</param>
    public ServiceSelector(OrbitClient client, OrbitServiceTarget target, TimeSpan? failureCooldown = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(target);
        var cooldown = failureCooldown ?? TimeSpan.FromSeconds(10);
        if (cooldown < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(failureCooldown));
        (_client, _target, _cooldownMs, _stopping) = (client, target, (long)cooldown.TotalMilliseconds, _stop.Token);
    }

    /// <summary>选择一个可用实例。首次调用会等待列表到达。</summary>
    /// <exception cref="HttpRequestException">没有可用实例，或从未取得过列表。InnerException 为读取失败的原因。</exception>
    public async ValueTask<ServiceEndpoint> SelectAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_stopping.IsCancellationRequested, this);
        // 不继承首个调用方的上下文，避免把一次请求的跟踪信息带入长期订阅。
        if (Interlocked.Exchange(ref _started, 1) == 0)
            ThreadPool.UnsafeQueueUserWorkItem(static selector => _ = selector.RunAsync(), this, preferLocal: false);
        if (!_ready.Task.IsCompleted) await _ready.Task.WaitAsync(ct).ConfigureAwait(false);
        var state = _state;
        if (state.Endpoints is not { Count: > 0 } endpoints)
            throw new HttpRequestException(state.Endpoints is null
                ? $"无法从 Orbit 读取服务 {_target.Service} 的实例。"
                : $"服务 {_target.Service} 没有可用实例。", state.Error);
        if (!_failed.IsEmpty)
        {
            // 全部实例都刚发生故障时仍要尝试，避免一次网络抖动让服务彻底不可用。
            var now = Environment.TickCount64;
            var working = endpoints.Where(item => !_failed.TryGetValue(item.Address, out var until) || until <= now).ToArray();
            if (working.Length > 0) endpoints = working;
        }
        return WeightedRandom.Pick(endpoints, static item => item.Weight);
    }

    /// <summary>报告实例连接失败，在冷却时间内优先选择其他实例。只影响当前进程。</summary>
    public void ReportFailure(ServiceEndpoint endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        _failed[endpoint.Address] = Environment.TickCount64 + _cooldownMs;
    }

    /// <summary>停止订阅，不释放客户端。</summary>
    public void Dispose()
    {
        _stop.Cancel();
        _ready.TrySetException(new ObjectDisposedException(nameof(ServiceSelector)));
        _ = _ready.Task.Exception;
    }

    private async Task RunAsync()
    {
        while (!_stopping.IsCancellationRequested)
        {
            try
            {
                await foreach (var update in _target.StreamAsync(_client, _stopping).ConfigureAwait(false))
                {
                    if (!update.IsStale) Publish(new(update.Value, null));
                    else if (_state.Endpoints is null) await LoadSnapshotAsync().ConfigureAwait(false);
                }
            }
            catch (Exception) when (_stopping.IsCancellationRequested) { return; }
            catch (OrbitException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                or HttpStatusCode.NotFound)
            {
                Publish(new([], ex));
            }
            catch (Exception ex)
            {
                Publish(_state with { Error = ex });
            }
            await Task.Delay(RetryDelay, _stopping).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    // 进程启动时注册中心不可用，启用了离线快照的客户端仍可读到上次的列表。
    private async Task LoadSnapshotAsync()
    {
        try { Publish(new((await _target.ReadAsync(_client, _stopping).ConfigureAwait(false)).Value, null)); }
        catch (Exception ex) when (!_stopping.IsCancellationRequested) { Publish(new(null, ex)); }
    }

    private void Publish(State state)
    {
        _state = state;
        if (state.Endpoints is { } endpoints && !_failed.IsEmpty)
        {
            var current = endpoints.Select(item => item.Address).ToHashSet();
            foreach (var address in _failed.Keys.Where(address => !current.Contains(address))) _failed.TryRemove(address, out _);
        }
        _ready.TrySetResult();
    }

    private sealed record State(IReadOnlyList<ServiceEndpoint>? Endpoints, Exception? Error);
}
