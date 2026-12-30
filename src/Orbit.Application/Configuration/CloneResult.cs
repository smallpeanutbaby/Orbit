namespace Orbit.Application.Configuration;

/// <summary>克隆只返回目的修订号或待审批编号，未使用的编号为零，不回显正文。</summary>
public sealed record CloneResult(long Revision, long ApprovalId);
