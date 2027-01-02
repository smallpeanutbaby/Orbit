using System.Data.Common;

namespace Orbit.Infrastructure.Database;

/// <summary>
/// 一次数据库访问的事务，没有提交就释放时回滚。连接已经断开时回滚也会失败，此时不再报告，
/// 否则会取代原来的错误，调用方无法判断是数据库不可用，读取也就不会改用副本。
/// 连接在释放的同时断开时，SqlClient 会抛出 NullReferenceException，因此不能按错误类型区分。
/// </summary>
internal sealed class StoreTransaction(DbTransaction current) : IAsyncDisposable
{
    private bool _committed;

    /// <summary>供各条语句使用的事务。</summary>
    public DbTransaction Current => current;

    /// <summary>提交事务。</summary>
    public async Task CommitAsync(CancellationToken cancel)
    {
        await current.CommitAsync(cancel);
        _committed = true;
    }

    /// <summary>提交语句已经随最后一次写入执行，不再单独提交。</summary>
    public void MarkCommitted() => _committed = true;

    /// <summary>释放事务，尚未提交的修改由数据库撤销。</summary>
    public async ValueTask DisposeAsync()
    {
        try { await current.DisposeAsync(); }
        catch (Exception) when (!_committed) { }
    }
}
