namespace Orbit.Application.Streaming;

/// <summary>
/// 把许多连接的同类数据库操作合并执行。同一时刻只执行一批，期间到达的调用进入下一批，
/// 空闲时不增加等待，大量连接同时到达时数据库开销也不随连接数增长。
/// </summary>
/// <param name="run">执行一批，返回由这一批共用的结果。</param>
/// <param name="limit">每批最多包含的调用数。</param>
internal sealed class SharedCalls<TItem, TResult>(Func<IReadOnlyCollection<TItem>, Task<TResult>> run, int limit = int.MaxValue)
{
    private readonly Lock _gate = new();
    private readonly Queue<Batch> _waiting = [];
    private Batch? _open;
    private bool _running;

    private sealed class Batch
    {
        internal readonly List<TItem> Items = [];
        internal readonly TaskCompletionSource<TResult> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>加入下一批。操作一定在本次调用之后开始，一批失败时其中的每次调用都收到同一个异常。</summary>
    internal Task<TResult> Run(TItem item)
    {
        lock (_gate)
        {
            if (_open is null || _open.Items.Count >= limit) _waiting.Enqueue(_open = new());
            _open.Items.Add(item);
            if (!_running)
            {
                _running = true;
                // 共享任务不继承第一个请求的上下文和身份。
                using (ExecutionContext.SuppressFlow())
                    _ = Task.Run(RunAsync, CancellationToken.None);
            }
            return _open.Result.Task;
        }
    }

    private async Task RunAsync()
    {
        while (true)
        {
            Batch? batch;
            lock (_gate)
            {
                if (!_waiting.TryDequeue(out batch))
                {
                    _running = false;
                    return;
                }
                // 封口后不再加入新的调用，可以安全读取。
                if (batch == _open) _open = null;
            }
            try { batch.Result.SetResult(await run(batch.Items)); }
            catch (Exception ex) { batch.Result.SetException(ex); }
        }
    }
}
