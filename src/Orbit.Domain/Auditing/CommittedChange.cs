namespace Orbit.Domain.Auditing;

/// <summary>一次已提交变更的动作和对象，取自同一事务写入的审计。</summary>
/// <param name="NamespaceId">变更所在的命名空间。</param>
/// <param name="Action">审计动作。</param>
/// <param name="Target">审计目标。</param>
/// <param name="Time">提交时的数据库时间，Unix 毫秒。</param>
/// <param name="Actor">操作者。</param>
public sealed record CommittedChange(string NamespaceId, string Action, string Target, long Time = 0, string Actor = "");
