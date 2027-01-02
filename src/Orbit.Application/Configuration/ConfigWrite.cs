using Orbit.Domain.Configuration;

namespace Orbit.Application.Configuration;

/// <summary>等待写入的一项配置变更。</summary>
/// <param name="Actor">审计记录的操作者。</param>
/// <param name="Change">变更内容。</param>
/// <param name="Cancel">等待写锁期间调用方已经取消时，不再写入这一项。</param>
internal sealed record ConfigWrite(string Actor, Change Change, CancellationToken Cancel = default);
