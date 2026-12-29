namespace Orbit.Http.Configuration;

/// <summary>Revision 指向恢复来源，ExpectedRevision 约束目标状态，恢复已删除配置时须显式指定零。</summary>
internal sealed record RestoreRequest(string? Key, long Revision, long? ExpectedRevision,
    string? NamespaceId = null, string? Group = null) : ConfigAddress(Key, NamespaceId, Group);
