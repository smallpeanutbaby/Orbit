using Microsoft.Data.Sqlite;

namespace Orbit.Infrastructure.Database;

/// <summary>
/// 让本进程的 SQLite 写入依次执行。SQLite 同一时刻只允许一个写事务，驱动抢不到锁时会占用线程并每隔 150 毫秒重试，
/// 等待时长取决于运气。先在此处异步排队，等待期间不占用线程，前一个写入结束后立即轮到下一个。
/// 其他进程持有的锁仍由驱动等待。
/// </summary>
internal sealed class WriteQueue(TimeSpan patience)
{
    // SQLITE_BUSY。排队超时与驱动等锁超时使用同一错误码，上层统一按存储暂不可用处理。
    private const int Busy = 5;
    private readonly SemaphoreSlim _turn = new(1, 1);

    /// <summary>等待轮到自己。释放返回值后下一个写入才能开始，因此必须晚于事务和连接释放。</summary>
    /// <exception cref="SqliteException">在限定时间内没有轮到。</exception>
    internal async Task<IDisposable> EnterAsync(CancellationToken ct)
    {
        if (!await _turn.WaitAsync(patience, ct)) throw new SqliteException("等待其他写入完成超时。", Busy);
        return new Turn(_turn);
    }

    private sealed class Turn(SemaphoreSlim turn) : IDisposable
    {
        private SemaphoreSlim? _turn = turn;

        public void Dispose() => Interlocked.Exchange(ref _turn, null)?.Release();
    }
}
