namespace Orbit.Application.Caching;

/// <summary>
/// 一个配置或服务在内存中的位置。读取数据库之前先占位并记下版本，读取期间发生变更时版本会增加，
/// 因此较早开始的读取不会把旧内容放回内存。
/// </summary>
internal sealed class CacheSlot(string target, object key)
{
    private readonly Lock _gate = new();
    private volatile CacheEntry? _entry;
    private long _version;
    private long _lastRead;
    private bool _removed;

    /// <summary>与审计中的目标写法相同，用来查找变更涉及的内容。</summary>
    internal string Target => target;

    /// <summary>完整的键。名称中可以含有斜杠，不同的键可能得到相同的目标。</summary>
    internal object Key => key;

    internal CacheEntry? Entry => _entry;

    /// <summary>最近一次读取的时刻，内存不足时优先保留最近读过的内容。</summary>
    internal long LastRead { get => Interlocked.Read(ref _lastRead); set => Interlocked.Exchange(ref _lastRead, value); }

    internal long Version
    {
        get { lock (_gate) return _version; }
    }

    /// <summary>保存读取结果，返回占用的变化。读取期间已有变更，或位置已被移除时不保存。</summary>
    internal long Put(CacheEntry entry, long version)
    {
        lock (_gate) return _removed || version != _version ? 0 : Replace(entry);
    }

    /// <summary>内容已经变更，返回占用的变化。</summary>
    internal long Invalidate()
    {
        lock (_gate)
        {
            _version++;
            return Replace(null);
        }
    }

    /// <summary>不再使用此位置，之后完成的读取不会再放入内容。</summary>
    internal long Remove()
    {
        lock (_gate)
        {
            _removed = true;
            return Replace(null);
        }
    }

    /// <summary>没有内容时停用此位置，返回是否已停用。</summary>
    internal bool TryRetire()
    {
        lock (_gate) return _removed = _removed || _entry is null;
    }

    private long Replace(CacheEntry? entry)
    {
        var change = (entry?.Bytes ?? 0) - (_entry?.Bytes ?? 0);
        _entry = entry;
        return change;
    }
}
