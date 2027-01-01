namespace Orbit.Client.Applications;

/// <summary>关联配置的已发布版本摘要。ModifiedAt 是 Unix 毫秒时间。</summary>
public sealed record LinkedConfig(string NamespaceId, string Group, string Key, string Format,
    long Revision, long ModifiedAt, string Description = "");
