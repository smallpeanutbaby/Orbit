namespace Orbit.Application.Caching;

/// <summary>保留在内存中的一项内容，写入后不再改变。</summary>
/// <param name="Content">配置版本或实例列表。</param>
/// <param name="Until">最晚使用到此时刻，采用本机单调时钟。</param>
/// <param name="Bytes">估算的内存占用。</param>
internal sealed record CacheEntry(object Content, long Until, long Bytes);
