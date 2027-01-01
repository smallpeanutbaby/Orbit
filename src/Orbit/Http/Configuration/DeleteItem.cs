namespace Orbit.Http.Configuration;

/// <summary>待删除的一个配置，命名空间由整批统一指定。</summary>
internal sealed record DeleteItem(string? Key, string? Group = null, long? ExpectedRevision = null);
