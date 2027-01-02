using Orbit.Application.Abstractions;

namespace Orbit.UnitTests.Support;

/// <summary>供后台读取循环使用的存储替身。读取与测试中的修改互斥，并统计读取次数、模拟数据库故障。</summary>
internal sealed class FeedStore : IOrbitStore
{
    private readonly TestStore _data = new();
    private readonly Lock _gate = new();
    private int _reads;

    /// <summary>停用后的读取抛出此类异常。</summary>
    public bool IsUnavailable(Exception error) => error is IOException;

    /// <summary>成功和失败的读取事务总数。</summary>
    internal int Reads => Volatile.Read(ref _reads);

    /// <summary>为真时每次读取都抛出异常。</summary>
    internal volatile bool Down;

    /// <summary>模拟一次提交。是否写审计、是否通知本机由用例决定。</summary>
    internal void Change(Action<TestStore> change)
    {
        lock (_gate) change(_data);
    }

    public Task<T> Read<T>(string cluster, Func<IReadSession, Task<T>> query, CancellationToken cancel)
    {
        Interlocked.Increment(ref _reads);
        if (Down) throw new IOException("数据库不可用");
        lock (_gate)
        {
            var result = _data.Read(cluster, query, cancel);
            // 替身中的查询都同步完成，不会在释放锁之后继续访问数据。
            Assert.True(result.IsCompleted);
            return result;
        }
    }

    public Task<T> Write<T>(string cluster, string? guard, Func<IWriteSession, Task<T>> command, CancellationToken cancel,
        WriteTargets? targets = null)
    {
        if (Down) throw new IOException("数据库不可用");
        lock (_gate)
        {
            var result = _data.Write(cluster, guard, command, cancel, targets);
            Assert.True(result.IsCompleted);
            return result;
        }
    }
}
