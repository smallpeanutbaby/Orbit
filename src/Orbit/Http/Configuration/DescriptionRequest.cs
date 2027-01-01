namespace Orbit.Http.Configuration;

/// <summary>修改配置的说明。空字符串表示移除，不能省略，以免漏写时误删。</summary>
internal sealed record DescriptionRequest(string? Key, string? Description, string? NamespaceId = null, string? Group = null)
    : ConfigAddress(Key, NamespaceId, Group);
