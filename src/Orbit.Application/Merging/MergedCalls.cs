namespace Orbit.Application.Merging;

/// <summary>
/// 把同时到达的同类数据库操作合并成一批，每次调用仍得到自己的结果。同一个键在前一批完成后才执行下一批，
/// 期间到达的调用进入下一批，空闲时不增加等待。不同的键互不影响。
/// </summary>
/// <param name="run">执行一批，按顺序返回每项的结果。抛出异常表示整批都没有生效。</param>
/// <param name="limit">每批最多包含的调用数。</param>
/// <param name="lanes">同一个键最多同时执行的批数。写入必须为 1，否则后到的写入可能先完成。</param>
/// <param name="separable">
/// 判断整批失败后能否逐个重做。某一项的数据损坏时，只有访问它的调用失败。连接中断时不能重做，因为提交可能已经生效。
/// </param>
public sealed class MergedCalls<TKey, TItem, TResult>(
    Func<TKey, IReadOnlyList<TItem>, CancellationToken, Task<IReadOnlyList<Outcome<TResult>>>> run, int limit,
    int lanes = 1, Func<Exception, bool>? separable = null) where TKey : notnull
{
    // 数据库没有响应时，一批可能要等很久。超过此时间就开始执行下一批，恢复后新到达的调用不必等旧的一批失败。
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(20);
    private readonly Lock _gate = new();
    // 只保留正在执行的键，处理完后移除，不会随出现过的键增长。
    private readonly Dictionary<TKey, Line> _lines = [];

    private sealed class Line
    {
        internal readonly Queue<Call> Waiting = [];
        internal int Running;
    }

    private sealed record Call(TItem Item, CancellationToken Cancel)
    {
        internal TaskCompletionSource<Outcome<TResult>> Result { get; } = new();
    }

    /// <summary>加入下一批。操作一定在本次调用之后开始。开始执行之前取消的调用不会生效。</summary>
    public async Task<TResult?> Run(TKey key, TItem item, CancellationToken cancel)
    {
        var call = new Call(item, cancel);
        bool idle;
        lock (_gate)
        {
            if (!_lines.TryGetValue(key, out var line)) _lines[key] = line = new();
            line.Waiting.Enqueue(call);
            idle = line.Running < lanes;
            if (idle) line.Running++;
        }
        // 空闲时直接在当前线程开始，省去一次线程切换。共享任务不继承第一个请求的上下文和身份。
        if (idle)
            using (ExecutionContext.SuppressFlow())
                _ = DrainAsync(key);
        return (await call.Result.Task.WaitAsync(cancel)).Get();
    }

    private async Task DrainAsync(TKey key)
    {
        while (Next(key) is { } batch)
        {
            var running = ExecuteAsync(key, batch);
            // SQLite 同步执行。让出线程，第一个调用不必等待后面的各批。
            if (running.IsCompleted) await Task.Yield();
            else await running.WaitAsync(Patience).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private List<Call>? Next(TKey key)
    {
        lock (_gate)
        {
            var line = _lines[key];
            var batch = new List<Call>(Math.Min(line.Waiting.Count, limit));
            while (batch.Count < limit && line.Waiting.TryDequeue(out var call))
                if (!call.Cancel.IsCancellationRequested) batch.Add(call);
            if (batch.Count > 0) return batch;
            if (--line.Running == 0) _lines.Remove(key);
            return null;
        }
    }

    private async Task ExecuteAsync(TKey key, List<Call> batch)
    {
        using var deadline = new CancellationTokenSource(Deadline);
        try
        {
            var results = await run(key, batch.ConvertAll(call => call.Item), deadline.Token);
            for (var i = 0; i < batch.Count; i++) Complete(batch, batch[i], results[i], null);
        }
        catch (Exception error) when (batch.Count > 1 && error is not OperationCanceledException && separable?.Invoke(error) == true)
        {
            foreach (var call in batch) await ExecuteAsync(key, [call]);
        }
        catch (Exception error)
        {
            // 时限到期与请求取消无关，不能让调用方误以为是自己取消的。
            var cause = error is OperationCanceledException ? new TimeoutException("数据库没有及时响应。", error) : error;
            foreach (var call in batch) Complete(batch, call, default, cause);
        }
    }

    // 只有一个调用时在当前线程继续处理它的结果。多个调用分散到各线程，互相不等待，也不拖延下一批。
    private static void Complete(List<Call> batch, Call call, Outcome<TResult> outcome, Exception? error)
    {
        if (batch.Count == 1) Finish();
        else ThreadPool.UnsafeQueueUserWorkItem(static finish => finish(), Finish, preferLocal: true);

        void Finish()
        {
            if (error is null) call.Result.TrySetResult(outcome);
            else call.Result.TrySetException(error);
        }
    }
}
