namespace Orbit.Client.Configuration;

/// <summary>配置列表中的一项，不含正文。</summary>
/// <param name="NamespaceId">命名空间。</param>
/// <param name="Group">分组。</param>
/// <param name="Key">配置键名。</param>
/// <param name="Format">配置格式。</param>
/// <param name="Revision">当前修订号。</param>
/// <param name="ModifiedAt">最后修改时间，Unix 毫秒。</param>
/// <param name="Description">用途说明，没有填写时为空字符串。</param>
/// <param name="Match">按正文查找时第一处匹配的位置，其他查询为 null。</param>
public sealed record ConfigSummary(string NamespaceId, string Group, string Key, string Format, long Revision, long ModifiedAt,
    string Description = "", ConfigMatch? Match = null);
