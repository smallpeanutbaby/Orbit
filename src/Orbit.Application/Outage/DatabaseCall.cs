namespace Orbit.Application.Outage;

/// <summary>限定等待一次数据库访问的时间。部分驱动在建立连接时不响应取消，不再等待的访问留在后台自行失败。</summary>
internal static class DatabaseCall
{
    /// <summary>等待访问结束、超过时限，或者收到放弃等待的信号。</summary>
    /// <param name="call">一次完整的数据库访问，停止等待后它的取消标记会触发。</param>
    /// <param name="patience">最长等待时间，可以为无限。</param>
    /// <param name="clock">计时使用的时钟。</param>
    /// <param name="giveUp">数据库已经确认不可用时触发，此时抛出取消异常。</param>
    /// <param name="ct">随请求取消。</param>
    /// <exception cref="TimeoutException">超过时限。</exception>
    internal static async Task<T> Run<T>(Func<CancellationToken, Task<T>> call, TimeSpan patience, TimeProvider clock,
        CancellationToken giveUp, CancellationToken ct)
    {
        var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var wait = giveUp.CanBeCanceled ? CancellationTokenSource.CreateLinkedTokenSource(ct, giveUp) : null;
        var task = call(stop.Token);
        try { return await task.WaitAsync(patience, clock, wait?.Token ?? ct); }
        finally
        {
            // 取消回调可能需要另建连接通知数据库，同样不能等待。
            var cancelled = task.IsCompleted ? Task.CompletedTask : stop.CancelAsync();
            _ = Task.WhenAll(task, cancelled).ContinueWith(done =>
            {
                _ = done.Exception;
                stop.Dispose();
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }
}
