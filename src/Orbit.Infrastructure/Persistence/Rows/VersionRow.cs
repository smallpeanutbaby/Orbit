using Orbit.Domain.Configuration;

namespace Orbit.Infrastructure.Persistence.Rows;

/// <summary>数据库行允许正文为 NULL，兼容迁移时读取删除标记和监听时仅投影修订号。</summary>
internal sealed class VersionRow
{
    /// <summary>业务所在的命名空间，对应 ns。</summary>
    public string NamespaceId { get; set; } = "";

    /// <summary>业务分组，对应 grp。</summary>
    public string GroupName { get; set; } = "";

    /// <summary>在同一命名空间和分组中标识配置的名称。</summary>
    public string DataId { get; set; } = "";

    /// <summary>配置正文格式，如 text 或 yaml。</summary>
    public string Kind { get; set; } = "";

    /// <summary>配置正文。删除标记或仅查询修订号时为 null，空字符串表示有效正文。</summary>
    public string? Content { get; set; }

    /// <summary>全库共享的配置修订号，旧库迁移时保留原值。</summary>
    public long Revision { get; set; }

    /// <summary>发布或删除的 Unix 毫秒时间。</summary>
    public long Modified { get; set; }

    /// <summary>旧版 SQLite 导入时保留原有字段，新接口无需读取该字段。</summary>
    public string Digest { get; set; } = "";

    /// <summary>此行所属的配置键。</summary>
    public ConfigKey Identity() => new(NamespaceId, GroupName, DataId);

    /// <summary>只转换带有正文的版本，避免将删除标记误作空配置返回。</summary>
    public ConfigVersion Map() => new(NamespaceId, GroupName, DataId, Kind,
        Content ?? throw new InvalidDataException("配置记录异常。"), Revision, Modified);
}
