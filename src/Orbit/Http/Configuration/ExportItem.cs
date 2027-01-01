using System.Text.Json.Serialization;

namespace Orbit.Http.Configuration;

/// <summary>可以直接用于导入的一条配置。没有说明时不输出该字段，旧版本也能导入。</summary>
internal sealed record ExportItem(string Group, string Key, string Format, string Content,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Description)
{
    /// <summary>默认只允许新建，覆盖已有配置须由操作者改为目标的修订号。</summary>
    public long ExpectedRevision => 0;
}
