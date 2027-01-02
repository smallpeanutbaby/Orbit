namespace Orbit.Infrastructure.Persistence.Rows;

/// <summary>一个配置版本在同一键的全部版本中的位置，最新的为 1。</summary>
internal sealed class PositionRow
{
    public string Id { get; set; } = "";
    public long Revision { get; set; }
    public long Position { get; set; }
}
