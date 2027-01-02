using System.Net;

namespace Orbit.Client.Services;

/// <summary>把服务订阅转换为可以持续用于转发的实例列表，隔离注册中心的断线、重启和临时错误。</summary>
internal sealed class ServiceTracker(OrbitServiceTarget target, OrbitClient client,
    Action<IReadOnlyList<ServiceEndpoint>> publish, Action<Exception>? report, TimeSpan reconnectGrace)
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);
    private IReadOnlyList<ServiceEndpoint>? _published;
    private IReadOnlyList<ServiceEndpoint> _live = [];
    private List<ServiceEndpoint> _retained = [];
    private long _graceEnds;
    private bool _lost;
    private bool _protecting;

    internal async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await FollowAsync(ct).ConfigureAwait(false); }
            catch (Exception) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                Lose();
                if (ex is OrbitException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                        or HttpStatusCode.NotFound }) Publish([], chosen: true);
                report?.Invoke(ex);
            }
            // 一般断线由 SDK 快速重连，这里只处理需要间隔较久再试的错误。
            await Task.Delay(RetryDelay, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private async Task FollowAsync(CancellationToken ct)
    {
        await using var updates = target.StreamAsync(client, ct).GetAsyncEnumerator(ct);
        while (true)
        {
            var next = updates.MoveNextAsync().AsTask();
            if (_retained.Count > 0)
            {
                var left = TimeSpan.FromMilliseconds(Math.Max(0, _graceEnds - Environment.TickCount64));
                if (await Task.WhenAny(next, Task.Delay(left, ct)).ConfigureAwait(false) != next && !ct.IsCancellationRequested)
                {
                    // 宽限期内没有重新出现的实例确实已经下线。
                    _retained = [];
                    Publish(_live, _protecting);
                }
            }
            if (!await next.ConfigureAwait(false)) return;
            if (updates.Current.IsStale) await DisconnectedAsync(ct).ConfigureAwait(false);
            else if (updates.Current.IsLocal) Replace(updates.Current.Value);
            else Receive(updates.Current.Value, updates.Current.IsProtected);
        }
    }

    private void Receive(IReadOnlyList<ServiceEndpoint> live, bool held)
    {
        if (_lost)
        {
            // 注册中心停机期间无法续约，恢复后的首份列表会缺少仍在运行、尚未重新注册的实例。
            _lost = false;
            _retained = [.. _published ?? []];
            _graceEnds = Environment.TickCount64 + (long)reconnectGrace.TotalMilliseconds;
        }
        _live = live;
        if (_retained.Count > 0)
        {
            // 重新出现过的实例不再保留，之后注销可以立即生效。
            var addresses = live.Select(item => item.Address).ToHashSet();
            _retained.RemoveAll(item => addresses.Contains(item.Address));
        }
        Publish([.. live, .. _retained], held);
    }

    // 本地应急文件由运维填写，完全按照其中的内容执行，不保留之前的实例，也不受推空保护影响。
    private void Replace(IReadOnlyList<ServiceEndpoint> local)
    {
        (_lost, _retained, _live) = (false, [], local);
        Publish(local, chosen: true);
    }

    private async Task DisconnectedAsync(CancellationToken ct)
    {
        Lose();
        if (_published is not null)
        {
            report?.Invoke(new IOException("与 Orbit 的订阅连接已断开。"));
            return;
        }
        // 启动时注册中心不可用，改用上次留下的本地快照。没有快照时只报告一次，订阅继续在后台重连。
        try { Publish(await target.ReadAsync(client, ct).ConfigureAwait(false)); }
        catch (Exception ex) when (!ct.IsCancellationRequested) { report?.Invoke(ex); }
    }

    // 断线期间保持已发布的列表不变，重连后再重新计算需要保留的实例。
    private void Lose()
    {
        _lost = true;
        _retained = [];
    }

    private void Publish(IReadOnlyList<ServiceEndpoint> endpoints, bool held = false, bool chosen = false)
    {
        // 订阅自身已有推空保护，用 held 表示。用本地快照启动、重连后才发现列表为空时，由这里保护。
        var empty = client.EmptyProtection && !chosen && endpoints.Count == 0 && _published is { Count: > 0 };
        var protecting = held || empty;
        if (protecting && !_protecting) report?.Invoke(new EmptyListException());
        _protecting = protecting;
        if (empty) return;
        _published = endpoints;
        publish(endpoints);
    }
}
