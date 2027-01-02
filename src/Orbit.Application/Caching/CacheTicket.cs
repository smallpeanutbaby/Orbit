namespace Orbit.Application.Caching;

/// <summary>一次准备放入内存的读取。须在访问数据库之前取得，读取结束后释放。</summary>
internal sealed class CacheTicket(CacheSpace space, CacheSlot slot, long startedAt, long cursor) : IDisposable
{
    internal CacheSpace Space => space;

    internal CacheSlot Slot => slot;

    internal long Version { get; } = slot.Version;

    /// <summary>早于本次读取的数据库时间，用来换算租约到期的时刻。</summary>
    internal long StartedAt => startedAt;

    /// <summary>读取之前已经核对过的变更编号。读到的数据早于这次变更，说明连接的是尚未停止的旧主库。</summary>
    internal long Cursor => cursor;

    public void Dispose() => space.Release(slot);
}
