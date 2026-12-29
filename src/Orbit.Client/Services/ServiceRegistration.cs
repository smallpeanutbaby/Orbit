using System.Net;
using Orbit.Client.Http;

namespace Orbit.Client.Services;

/// <summary>管理一个临时实例的心跳、断线恢复和注销。使用 await using 保证退出时等待后台任务结束。</summary>
public sealed class ServiceRegistration : IAsyncDisposable
{
    internal const string OwnerKey = "orbit.registration";
    private readonly ServiceClient _services;
    private readonly InstanceKey _key;
    private readonly InstanceSettings _settings;
    private readonly CancellationTokenSource _stop;
    private readonly Lazy<Task> _dispose;
    private ServiceInstance _current;

    /// <summary>最近一次成功注册的响应。重建租约后会更新，普通心跳不会修改该快照。</summary>
    public ServiceInstance Current => Volatile.Read(ref _current);

    /// <summary>取消后正常完成。权限、并发冲突或协议错误会终止续约并通过此任务报告。</summary>
    public Task Completion { get; }

    internal ServiceRegistration(ServiceClient services, InstanceKey key, InstanceSettings settings,
        ServiceInstance initial, CancellationToken ct)
    {
        _services = services;
        _key = key;
        _settings = settings;
        _current = initial;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _dispose = new(StopAsync);
        Completion = RunAsync(_stop.Token);
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var delay = 0;
        var retry = 250;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(delay, ct).ConfigureAwait(false);
                try
                {
                    delay = await RenewAsync(ct).ConfigureAwait(false);
                    retry = 250;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && OrbitTransport.IsTransient(ex))
                {
                    // 即使重注册的响应丢失，也先用同一状态尝试续约，禁止直接重发创建请求。
                    delay = Random.Shared.Next(retry / 2, retry + 1);
                    retry = Math.Min(retry * 2, 5000);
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
            var next = await _services.RegisterAsync(_key, _settings, ct).ConfigureAwait(false);
            Volatile.Write(ref _current, next);
            return 100;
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
            try
            {
                await _services.UnregisterAsync(_key, Current.StateTag, limit.Token).ConfigureAwait(false);
            }
            catch (OrbitException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Conflict)
            {
                // 租约已过期或不属于本会话，不能无条件删除。
            }
        }
        finally { _stop.Dispose(); }
    }
}
