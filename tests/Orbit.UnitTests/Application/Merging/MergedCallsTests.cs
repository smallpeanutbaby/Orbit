using Orbit.Application.Merging;
using Orbit.Domain.Common;

namespace Orbit.UnitTests.Application.Merging;

/// <summary>验证合并执行的分批、隔离和恢复。测试控制每一批何时完成，不依赖实际耗时。</summary>
public sealed class MergedCallsTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
    private readonly Recorder _recorder = new();
    private readonly MergedCalls<string, int, int> _calls;

    public MergedCallsTests() => _calls = new(_recorder.Run, 3);

    /// <summary>空闲时立即执行，期间到达的调用按顺序进入下一批，每批数量有上限。</summary>
    [Fact]
    public async Task CombinesCallsThatArriveWhileOneBatchIsRunning()
    {
        var first = _calls.Run("a", 0, default);
        await _recorder.Started.WaitAsync(Limit);
        var waiting = Enumerable.Range(1, 5).Select(i => _calls.Run("a", i, default)).ToArray();
        _recorder.Release.Release(10);

        Assert.Equal(0, await first);
        var results = await Task.WhenAll(waiting);
        Assert.Equal([10, 20, 30, 40, 50], results);
        Assert.Equal(["a:0", "a:1,2,3", "a:4,5"], _recorder.Batches);
        // 全部完成后重新开始，不会停在之前的状态。
        Assert.Equal(60, await _calls.Run("a", 6, default));
    }

    /// <summary>一个键没有完成时，其他键照常执行。</summary>
    [Fact]
    public async Task KeysDoNotWaitForEachOther()
    {
        var blocked = _calls.Run("a", 1, default);
        await _recorder.Started.WaitAsync(Limit);
        var other = _calls.Run("b", 2, default);
        await _recorder.Started.WaitAsync(Limit);
        Assert.False(blocked.IsCompleted);
        _recorder.Release.Release(2);
        Assert.Equal(10, await blocked);
        Assert.Equal(20, await other);
    }

    /// <summary>业务错误只属于所在的调用，整批失败则由每次调用各自收到，之后的调用不受影响。</summary>
    [Fact]
    public async Task SeparatesItemErrorsFromBatchFailures()
    {
        var first = _calls.Run("a", 1, default);
        await _recorder.Started.WaitAsync(Limit);
        var invalid = _calls.Run("a", -1, default);
        var valid = _calls.Run("a", 2, default);
        _recorder.Release.Release(2);
        await first;
        Assert.Equal(ErrorCode.InvalidRequest, (await Assert.ThrowsAsync<Fault>(() => invalid)).Code);
        Assert.Equal(20, await valid);

        _recorder.Failure = new IOException("数据库不可用");
        _recorder.Release.Release(10);
        await Assert.ThrowsAsync<IOException>(() => _calls.Run("a", 3, default));
        // 执行时限到期不是调用方取消的，不能表现为取消。
        _recorder.Failure = new OperationCanceledException();
        await Assert.ThrowsAsync<TimeoutException>(() => _calls.Run("a", 4, default));
        _recorder.Failure = null;
        Assert.Equal(50, await _calls.Run("a", 5, default));
    }

    /// <summary>开始执行前取消的调用不会生效，执行中取消只结束等待。</summary>
    [Fact]
    public async Task SkipsCallsCancelledBeforeTheyStart()
    {
        using var running = new CancellationTokenSource();
        using var queued = new CancellationTokenSource();
        var first = _calls.Run("a", 1, running.Token);
        await _recorder.Started.WaitAsync(Limit);
        var abandoned = _calls.Run("a", 2, queued.Token);
        var kept = _calls.Run("a", 3, default);
        running.Cancel();
        queued.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned);
        _recorder.Release.Release(10);
        Assert.Equal(30, await kept);
        Assert.Equal(["a:1", "a:3"], _recorder.Batches);
    }

    /// <summary>前一批长时间没有完成时，新到达的调用不必等它失败。</summary>
    [Fact]
    public async Task DoesNotWaitForeverBehindAStuckBatch()
    {
        var stuck = _calls.Run("a", 1, default);
        await _recorder.Started.WaitAsync(Limit);
        var next = _calls.Run("a", 2, default);
        await _recorder.Started.WaitAsync(Limit);
        Assert.False(stuck.IsCompleted);
        _recorder.Release.Release(2);
        Assert.Equal(20, await next);
        Assert.Equal(10, await stuck);
    }

    private sealed class Recorder
    {
        internal readonly SemaphoreSlim Started = new(0);
        internal readonly SemaphoreSlim Release = new(0);
        internal readonly List<string> Batches = [];
        internal volatile Exception? Failure;

        internal async Task<IReadOnlyList<Outcome<int>>> Run(string key, IReadOnlyList<int> items, CancellationToken cancel)
        {
            lock (Batches) Batches.Add($"{key}:{string.Join(',', items)}");
            Started.Release();
            await Release.WaitAsync(cancel);
            if (Failure is { } failure) throw failure;
            return [.. items.Select(item => item < 0 ? new Outcome<int>(0, Fault.Invalid("负数")) : new(item * 10, null))];
        }
    }
}
