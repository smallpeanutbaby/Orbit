using Orbit.Domain.Clusters;

namespace Orbit.Application.Clusters;

/// <summary>在共享业务库提交前取得多数派确认。只向共识组提交数据库身份，禁止发送配置或凭据。</summary>
public interface IWriteConsensus
{
    /// <summary>已配置的共识组 ID。未启用时为空。</summary>
    string? Group { get; }

    /// <summary>
    /// 在取得数据库锁之前调用。最近一次请求未获多数派应答时先重新探测，仍不可用则直接拒绝写入。
    /// 通过不代表取得写入权，提交前仍须把返回的时刻交给 <see cref="Confirm"/>。
    /// </summary>
    Task<long> Ready(string cluster, CancellationToken ct);

    /// <summary>
    /// 校验持有者并推进写入序号。只有显式提升可交接给新数据库。ready 之后开始的其他请求已经失败时立即拒绝，
    /// 更早开始的失败可能错过刚恢复的多数派，不作为依据。
    /// </summary>
    Task<WriteFence> Confirm(string cluster, WriteFence current, string owner, CancellationToken ct,
        long ready = long.MaxValue);

    /// <summary>管理员可观察当前共识组的状态和最后一次本地提交水位。</summary>
    Task<ConsensusStatus> Status(string cluster, string node, WriteFence? fence, CancellationToken ct);
}
