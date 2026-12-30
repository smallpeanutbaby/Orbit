using Orbit.Application.Configuration;

namespace Orbit.Http.Configuration;

/// <summary>批量监听一次，限制单次请求中需要查询的键数。</summary>
internal sealed record WatchRequest(WatchItem?[]? Items, int TimeoutMs = 30_000, string? ClientId = null,
    string? AppId = null, Dictionary<string, string?>? Labels = null)
{
    internal Watch[] Probes()
    {
        if (Items is not { Length: >= 1 and <= 256 }) throw Fault.Invalid("items 须有 1 至 256 项。");
        return Items.Select(item => item?.ToWatch() ?? throw Fault.Invalid("监听项不能为 null。")).ToArray();
    }
}
