namespace Orbit.Http.Configuration;

/// <summary>修改配额须显式提交两个上限，避免拼漏字段导致不经意解除限制。</summary>
internal sealed record QuotaRequest(string? NamespaceId, long? MaxKeys, long? MaxBytes);
