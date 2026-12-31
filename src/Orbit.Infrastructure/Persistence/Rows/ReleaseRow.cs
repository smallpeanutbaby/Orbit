using Orbit.Domain.Configuration;

namespace Orbit.Infrastructure.Persistence.Rows;

/// <summary>申请的数据库投影。仅按编号取详情时选出正文，分页与灰度查询只载入元数据。</summary>
internal sealed class ReleaseRow
{
    public long Id { get; set; }
    public string NamespaceId { get; set; } = "";
    public string GroupName { get; set; } = "";
    public string DataId { get; set; } = "";
    public string Kind { get; set; } = "";
    public string? Content { get; set; }
    public string Digest { get; set; } = "";
    public long Baseline { get; set; }
    public int Percentage { get; set; }
    public string State { get; set; } = "";
    public string Author { get; set; } = "";
    public string? Reviewer { get; set; }
    public long CreatedAt { get; set; }
    public long UpdatedAt { get; set; }
    public string? Targets { get; set; }
    public int? Priority { get; set; }
    public int Deleted { get; set; }

    /// <summary>升级前的申请没有保存优先级。</summary>
    internal int Order => Priority ?? Canary.DefaultPriority;

    public ConfigKey Identity() => new(NamespaceId, GroupName, DataId);

    /// <summary>解密时从查询到的配置地址重建记录键，校验内容确实属于此申请。</summary>
    public ConfigRelease Map(SqlSessionContext context)
    {
        var key = Identity();
        var binding = ConfigProtection.Binding(RecordKey.Config(context.Cluster, key), Kind, CreatedAt, Baseline, Percentage, Author, Targets, Priority);
        var body = Content is null ? null : context.Protection.Reveal(Content, Digest, binding);
        return new(Id, new Change(key, Kind, body, Baseline), Percentage, State, Author, Reviewer, CreatedAt, UpdatedAt,
            CanaryTargets.Parse(Targets), Order);
    }

    public ReleaseSummary Summary() => new(Id, NamespaceId, GroupName, DataId, Kind, Deleted != 0,
        Baseline, Percentage, State, Author, Reviewer, CreatedAt, UpdatedAt, CanaryTargets.Parse(Targets), Order);
}
