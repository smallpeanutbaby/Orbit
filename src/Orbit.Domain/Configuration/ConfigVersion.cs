namespace Orbit.Domain.Configuration;

/// <summary>一次含正文的发布快照。Revision 是数据库生成的版本号，ModifiedAt 是 Unix 毫秒。</summary>
public sealed record ConfigVersion(
    string NamespaceId,
    string Group,
    string Key,
    string Format,
    string Content,
    long Revision,
    long ModifiedAt)
{
    /// <summary>取得这个版本所属的配置标识。</summary>
    public ConfigKey Identity() => new(NamespaceId, Group, Key);
}
