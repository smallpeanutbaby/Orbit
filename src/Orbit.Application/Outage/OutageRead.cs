namespace Orbit.Application.Outage;

/// <summary>一次读取的结果和来源。</summary>
/// <param name="Value">数据库中的当前值，或内存副本中的值。</param>
/// <param name="CapturedAt">取自副本时，为副本最后一次与数据库核对的时间。取自数据库时为空。</param>
public sealed record OutageRead<T>(T Value, DateTimeOffset? CapturedAt);
