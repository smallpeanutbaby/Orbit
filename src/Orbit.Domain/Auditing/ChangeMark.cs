namespace Orbit.Domain.Auditing;

/// <summary>命名空间的一次变更。编号和时间都相同才是同一次变更，数据库切换到另一份数据后，编号可能重复使用。</summary>
/// <param name="Id">审计编号，零表示还没有变更。</param>
/// <param name="Time">写入审计的时间，Unix 毫秒。</param>
public sealed record ChangeMark(long Id, long Time)
{
    /// <summary>还没有任何变更。</summary>
    public static ChangeMark None { get; } = new(0, 0);
}
