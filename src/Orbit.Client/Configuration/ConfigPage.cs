namespace Orbit.Client.Configuration;

/// <summary>一页配置。</summary>
/// <param name="Total">符合条件且有权查看的配置总数。</param>
/// <param name="Items">本页配置，最近修改的在前。</param>
public sealed record ConfigPage(long Total, IReadOnlyList<ConfigSummary> Items);
