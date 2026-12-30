using Orbit.Domain.Common;

namespace Orbit.Domain.Clusters;

/// <summary>一个 Orbit 集群的写入凭证。数据库身份在备库提升时更换，序号须由同一共识组单调推进。</summary>
public sealed record WriteFence(string QuorumId, string OwnerId, long Confirmed)
{
    /// <summary>过时应答、错误共识组和重复修订均不能提交本地事务。</summary>
    public WriteFence Advance(string quorumId, string owner, long revision)
    {
        if (quorumId != QuorumId || revision <= Confirmed || string.IsNullOrEmpty(owner))
            throw new Fault(ErrorCode.WriteNotConfirmed, "写入确认已过期或来自其他共识组。");
        return new(QuorumId, owner, revision);
    }
}
