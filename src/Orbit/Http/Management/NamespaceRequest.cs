namespace Orbit.Http.Management;

/// <summary>显式创建或编辑命名空间。省略描述时清空旧描述。</summary>
internal sealed record NamespaceRequest(string? NamespaceId, string? Description = null);
