using Orbit.Domain.Common;

namespace Orbit.Application.Configuration;

/// <summary>集群部署的发布策略，在所有直接修改入口统一执行。</summary>
public sealed record ReleasePolicy(bool RequireApproval)
{
    /// <summary>审批模式下即使是管理员也须使用申请流程。</summary>
    public void EnsureDirectWrite()
    {
        if (RequireApproval) throw new Fault(ErrorCode.ApprovalRequired, "已开启强制审批，请提交发布申请。");
    }
}
