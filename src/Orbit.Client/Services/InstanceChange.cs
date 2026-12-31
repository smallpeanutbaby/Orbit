namespace Orbit.Client.Services;

/// <summary>批量操作中的一项。</summary>
/// <param name="Key">实例的定位信息。</param>
/// <param name="Settings">注册或更新的设置，注销时忽略。</param>
/// <param name="ExpectedState">读取时的状态标记，提供时可以检测并发编辑。</param>
public sealed record InstanceChange(InstanceKey Key, InstanceSettings? Settings = null, string? ExpectedState = null);
