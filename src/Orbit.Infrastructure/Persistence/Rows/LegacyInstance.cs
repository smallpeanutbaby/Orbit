namespace Orbit.Infrastructure.Persistence.Rows;

/// <summary>旧版 SQLite 实例的分页位置和原始 JSON。</summary>
internal sealed record LegacyInstance(long Position, string Payload);
