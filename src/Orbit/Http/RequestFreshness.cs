using Microsoft.Net.Http.Headers;
using Orbit.Application.Caching;

namespace Orbit.Http;

/// <summary>判断请求能否接受节点内存中刚核对过的内容。没有声明时一律读取数据库。</summary>
internal static class RequestFreshness
{
    /// <summary>
    /// 请求头 Cache-Control 的 max-age 表示最多可以接受多少秒之前的内容。
    /// 0 秒、no-cache 和 no-store 都要求当前内容。无法识别的写法按没有声明处理。
    /// </summary>
    internal static bool AcceptsRecent(this HttpRequest request)
    {
        var header = request.Headers.CacheControl;
        return header.Count > 0 && CacheControlHeaderValue.TryParse(header.ToString(), out var value) &&
            value is { NoCache: false, NoStore: false } && value.MaxAge >= ReadCache.Freshness;
    }
}
