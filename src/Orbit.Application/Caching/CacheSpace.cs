using System.Collections.Concurrent;

namespace Orbit.Application.Caching;

/// <summary>一个命名空间保留在内存中的内容，以及最近一次与数据库核对的结果。</summary>
internal sealed class CacheSpace(string name)
{
    private volatile CacheCheck? _checked;
    private long _bytes;
    private long _lastRead;

    internal string Name => name;

    internal ConcurrentDictionary<string, CacheSlot> Configs { get; } = new(StringComparer.Ordinal);

    internal ConcurrentDictionary<string, CacheSlot> Services { get; } = new(StringComparer.Ordinal);

    internal IEnumerable<CacheSlot> Slots => Configs.Values.Concat(Services.Values);

    internal long Bytes => Interlocked.Read(ref _bytes);

    /// <summary>最近一次成功的核对，只由核对任务修改。为空表示尚未核对。</summary>
    internal CacheCheck? Checked { get => _checked; set => _checked = value; }

    internal long LastRead { get => Interlocked.Read(ref _lastRead); set => Interlocked.Exchange(ref _lastRead, value); }

    internal void Put(CacheSlot slot, CacheEntry entry, long version) => Interlocked.Add(ref _bytes, slot.Put(entry, version));

    /// <summary>
    /// 使一次变更涉及的内容失效。审计目标可能在配置或服务之后附有编号或实例地址，名称本身也可以含有这些分隔符，
    /// 因此逐个尝试可能的前缀。多失效一项只会多读一次数据库。
    /// </summary>
    internal void Invalidate(string target)
    {
        Drop(target);
        if (target.LastIndexOf('#') is > 0 and var mark) Drop(target[..mark]);
        for (var i = target.IndexOf('/'); i >= 0; i = target.IndexOf('/', i + 1)) Drop(target[..i]);

        void Drop(string text)
        {
            if (Configs.TryGetValue(text, out var config)) Interlocked.Add(ref _bytes, config.Invalidate());
            if (Services.TryGetValue(text, out var service)) Interlocked.Add(ref _bytes, service.Invalidate());
        }
    }

    /// <summary>无法判断哪些内容受影响时，全部重新读取。</summary>
    internal void InvalidateAll()
    {
        foreach (var slot in Slots) Interlocked.Add(ref _bytes, slot.Invalidate());
    }

    internal void Remove(CacheSlot slot)
    {
        Interlocked.Add(ref _bytes, slot.Remove());
        Detach(slot);
    }

    /// <summary>读取结束后没有可以保留的内容时移除位置，不存在的名称不会一直占用内存。</summary>
    internal void Release(CacheSlot slot)
    {
        if (slot.TryRetire()) Detach(slot);
    }

    private void Detach(CacheSlot slot)
    {
        var item = KeyValuePair.Create(slot.Target, slot);
        if (!Configs.TryRemove(item)) Services.TryRemove(item);
    }
}
