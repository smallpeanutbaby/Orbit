namespace Orbit.Domain.Configuration;

/// <summary>概览和查找接口使用的配置摘要。已删除配置显示删除标记的修订号和时间。</summary>
public sealed record ConfigMetadata(string NamespaceId, string Group, string Key, string Format, long Revision, long ModifiedAt);
