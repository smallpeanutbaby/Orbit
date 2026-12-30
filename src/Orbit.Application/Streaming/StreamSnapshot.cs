using Orbit.Domain.Configuration;
using Orbit.Domain.Naming;

namespace Orbit.Application.Streaming;

/// <summary>同一目标的观察者共享原始状态。实例筛选与灰度判断仍需按每位订阅者分别执行。</summary>
public sealed record StreamSnapshot(IReadOnlyList<Instance> Hosts, long Revision = 0, Canary? Canary = null)
{
    /// <summary>只对命中当前基线的客户端推送灰度修订号。没有发布或已删除时返回零。</summary>
    public long ForClient(string? clientId) =>
        clientId is not null && Canary is not null && Canary.Matches(clientId, Revision) ? Canary.Revision : Revision;
}
