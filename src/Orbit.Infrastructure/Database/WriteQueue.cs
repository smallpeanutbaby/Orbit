using Microsoft.Data.Sqlite;

namespace Orbit.Infrastructure.Database;

/// <summary>
/// 让本进程的 SQLite 写入按到达顺序异步排队。驱动等待写锁时会占住线程，同时到达的写入会把线程耗尽，
/// 持锁的写入收到共识应答后也没有线程继续提交。跨进程的竞争仍由数据库文件锁处理。
/// </summary>
internal sealed class WriteQueue(TimeSpan limit)
{
    private const int Busy = 5;
    private readonly SemaphoreSlim _turn = new(1, 1);

    /// <summary>轮到后返回，释放返回值即让出。等待超时与数据库锁超时使用相同的异常。</summary>
    public async Task<IDisposable> Enter(CancellationToken ct)
    {
        if (!await _turn.WaitAsync(limit, ct)) throw new SqliteException("等待写入超时。", Busy);
        return new Turn(_turn);
    }

    private sealed class Turn(SemaphoreSlim turn) : IDisposable
    {
        public void Dispose() => turn.Release();
    }
}
