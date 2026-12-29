namespace Orbit.Client.Services;

/// <summary>一页服务目录。</summary>
/// <param name="Total">当前查询范围内服务总数。</param>
/// <param name="Items">本页服务名。</param>
public sealed record ServicePage(int Total, IReadOnlyList<string> Items);
