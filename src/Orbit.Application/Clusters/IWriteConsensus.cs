using Orbit.Domain.Clusters;

namespace Orbit.Application.Clusters;

/// <summary>在共享业务库提交前取得多数派确认。只向共识组提交数据库身份，禁止发送配置或凭据。</summary>
public interface IWriteConsensus
{
    /// <summary>已配置的共识组 ID。未启用时为空。</summary>
    string? Group { get; }

    /// <summary>
    /// 在占用数据库写锁之前调用。上次确认失败时先核实能否取得多数派，不能则直接拒绝，避免持锁等待挡住其他写入。
    /// 返回值须交给 Confirm，用来识别等锁期间的失败。
    /// </summary>
    Task<long> Prepare(string cluster, CancellationToken ct);

    /// <summary>
    /// 校验持有者并推进写入序号。只有显式提升可交接给新数据库。在 prepared 之后开始的另一次确认已经失败时立即拒绝，
    /// 使排队的写入一起返回，不再逐个持锁等待。
    /// </summary>
    Task<WriteFence> Confirm(string cluster, WriteFence current, string owner, CancellationToken ct,
        long prepared = long.MaxValue);

    /// <summary>管理员可观察当前共识组的状态和最后一次本地提交水位。</summary>
    Task<ConsensusStatus> Status(string cluster, string node, WriteFence? fence, CancellationToken ct);
}
