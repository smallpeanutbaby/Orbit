using Orbit.Domain.Naming;

namespace Orbit.Application.Naming;

/// <summary>批量操作中的一项。</summary>
/// <param name="Key">实例的完整定位信息。</param>
/// <param name="Patch">注册或更新的设置，注销时忽略。</param>
/// <param name="ExpectedState">提供时要求实例的设置与读取时相同。</param>
public sealed record InstanceChange(InstanceKey Key, InstancePatch Patch, string? ExpectedState);
