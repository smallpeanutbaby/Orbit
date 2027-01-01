namespace Orbit.Infrastructure.Persistence.Rows;

/// <summary>配置说明的数据库投影。</summary>
internal sealed class DescriptionRow
{
    public string NamespaceId { get; set; } = "";
    public string GroupName { get; set; } = "";
    public string DataId { get; set; } = "";
    public string Description { get; set; } = "";
}
