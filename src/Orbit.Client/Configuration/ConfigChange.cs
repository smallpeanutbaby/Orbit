namespace Orbit.Client.Configuration;

/// <summary>监听返回的配置变化通知。若配置仍存在，重新读取即可得到当前正文。</summary>
/// <param name="NamespaceId">命名空间。</param>
/// <param name="Group">分组。</param>
/// <param name="Key">配置键名。</param>
/// <param name="Revision">当前版本，删除后为 0。</param>
/// <param name="Deleted">该键已删除。</param>
public sealed record ConfigChange(string NamespaceId, string Group, string Key, long Revision, bool Deleted);
