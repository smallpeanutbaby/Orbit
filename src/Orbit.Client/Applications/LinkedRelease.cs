namespace Orbit.Client.Applications;

/// <summary>应用用到的配置的审批记录，时间戳为 Unix 毫秒。删除标记与发布空文本分开表示。</summary>
public sealed record LinkedRelease(long Id, string NamespaceId, string Group, string Key, string Format, bool Delete,
    long ExpectedRevision, int Percentage, string Status, string Author, string? Reviewer, long CreatedAt, long UpdatedAt);
