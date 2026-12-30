namespace Orbit.Client.Configuration;

/// <summary>直接克隆返回目标修订号，强制审批时返回申请编号。两个字段仅有一项为正。</summary>
public sealed record CloneResult(long Revision, long ApprovalId);
