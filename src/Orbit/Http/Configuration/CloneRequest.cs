namespace Orbit.Http.Configuration;

/// <summary>必须指定源稳定版与目标空间，默认沿用原分组与键名，默认仅允许新建。</summary>
internal sealed record CloneRequest(string? NamespaceId, string? Group, string? Key, long SourceRevision,
    string? TargetNamespaceId, string? TargetGroup, string? TargetKey, long ExpectedRevision = 0);
