namespace Orbit.Domain.Configuration;

/// <summary>发布申请列表中的元数据。删除与空串由 Delete 明确区分。</summary>
public sealed record ReleaseSummary(long Id, string NamespaceId, string Group, string Key, string Format, bool Delete,
    long ExpectedRevision, int Percentage, string Status, string Author, string? Reviewer, long CreatedAt, long UpdatedAt,
    CanaryTargets? Targets = null, int Priority = Canary.DefaultPriority)
{
    /// <summary>在不查询数据库的场合将领域对象转换为无正文的列表投影。</summary>
    public static ReleaseSummary Of(ConfigRelease release)
    {
        var change = release.Change;
        var key = change.Key;
        return new(release.Id, key.NamespaceId, key.Group, key.Name, change.Format, change.Content is null,
            change.ExpectedRevision!.Value, release.Percentage, release.Status, release.Author,
            release.Reviewer, release.CreatedAt, release.UpdatedAt, release.Targets, release.Priority);
    }
}
