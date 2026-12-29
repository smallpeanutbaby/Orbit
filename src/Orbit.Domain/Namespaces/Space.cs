namespace Orbit.Domain.Namespaces;

/// <summary>命名空间由 ID 定位，描述可更新。仅由当前数据推导出的空间描述为空。</summary>
public sealed record Space(string NamespaceId, string Description);
