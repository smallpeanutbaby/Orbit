namespace Orbit.Infrastructure.Persistence.Rows;

/// <summary>轮换时只读取正文和认证所需的不可变列。两张表统一按主键游标分批。</summary>
internal sealed class ProtectedRow
{
    public long Id { get; set; }
    public string RecordKey { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Content { get; set; } = "";
    public string Digest { get; set; } = "";
    public long Created { get; set; }
    public long? Baseline { get; set; }
    public int? Percentage { get; set; }
    public string? Author { get; set; }
    public string? Targets { get; set; }
    public int? Priority { get; set; }

    /// <summary>必须复用新写入路径的字段顺序，确保轮换后历史仍可按原身份解密。</summary>
    public byte[] Binding() => ConfigProtection.Binding(RecordKey, Kind, Created, Baseline, Percentage, Author, Targets, Priority);
}
