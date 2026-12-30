namespace Orbit.Application.Clusters;

/// <summary>集群写入状态。成员、任期和领导者来自共识组，节点名表示本次请求的 Orbit 入口。</summary>
public sealed record ConsensusStatus(bool Enabled, string ClusterId, string NodeId, string? LeaderId,
    long Term, int Quorum, ConsensusMember[] Members, bool Writable, long Confirmed);
