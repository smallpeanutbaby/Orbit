using System.Net;
using Orbit.Client.Http;

namespace Orbit.Client.Services;

/// <summary>
/// 保持一条代表实例的连接，让注册中心尽快发现进程退出。连接断开只是提示，续约是否继续仍由心跳决定。
/// </summary>
/// <param name="connect">保持一条连接直到结束，服务端要求改连其他节点时返回应在多久之内重连。</param>
/// <param name="renew">要求立即续约一次。</param>
/// <param name="preferNext">下次改用其他节点。</param>
internal sealed class RegistrationLink(Func<string, Action, CancellationToken, Task<TimeSpan?>> connect, Action renew, Action preferNext)
{
    // 服务端默认在断开 2 秒后移除实例，首次重连必须在此之前完成。
    private const int FirstDelay = 500;
    private const int MaxDelay = 10_000;
    // 服务端版本较旧时不必频繁尝试，升级后会自动连上。
    private const int UnsupportedDelay = 30_000;
    private readonly Lock _gate = new();
    private CancellationTokenSource _attempt = new();
    private volatile bool _connected;
    private volatile Exception? _error;

    internal bool IsConnected => _connected;

    internal Exception? Error => _error;

    /// <summary>重新注册后代次已经改变，之前的连接不再有效，立即换用新的代次。</summary>
    internal void Restart()
    {
        lock (_gate) _attempt.Cancel();
    }

    /// <param name="generation">取得当前代次。</param>
    /// <param name="ct">停止托管时取消，连接随之关闭。</param>
    internal async Task RunAsync(Func<string?> generation, CancellationToken ct)
    {
        for (var delay = FirstDelay; !ct.IsCancellationRequested;)
        {
            CancellationTokenSource attempt;
            lock (_gate)
            {
                if (_attempt.IsCancellationRequested) _attempt = new();
                attempt = _attempt;
            }
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, attempt.Token);
            int pause;
            var moved = false;
            try
            {
                var within = await connect(generation() ?? throw Unsupported(), () =>
                {
                    (_connected, _error, delay) = (true, null, FirstDelay);
                }, stop.Token).ConfigureAwait(false);
                moved = within is not null;
                pause = Random.Shared.Next((int)Math.Min(MaxDelay, within?.TotalMilliseconds ?? FirstDelay) + 1);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (OperationCanceledException) when (attempt.IsCancellationRequested) { continue; }
            // 权限错误和地址冲突由心跳报告，这里只需隔一段时间再试。
            catch (Exception ex)
            {
                _error = ex;
                if (!_connected) preferNext();
                var unsupported = ex is NotSupportedException or OrbitException
                {
                    StatusCode: HttpStatusCode.NotFound, Code: not OrbitErrorCodes.InstanceNotFound
                };
                pause = unsupported ? UnsupportedDelay : Random.Shared.Next(delay + 1);
                delay = Math.Min(MaxDelay, delay * 2);
            }
            finally { _connected = false; }
            // 连接一时建立不起来时，先续约一次表明进程仍在运行。
            await Task.Delay(pause, stop.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (!moved && !stop.IsCancellationRequested) renew();
        }
    }

    private static NotSupportedException Unsupported() => new("服务端版本较旧，不支持连接断开后立即移除实例。");
}
