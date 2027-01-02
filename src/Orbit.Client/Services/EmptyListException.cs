namespace Orbit.Client.Services;

/// <summary>
/// 推空保护生效。只交给 <see cref="OrbitServiceTarget.TrackAsync"/> 的报告回调，此时订阅正常，已发布的列表保持不变。
/// </summary>
public sealed class EmptyListException : Exception
{
    internal EmptyListException() : base("收到空的实例列表，推空保护继续使用最后一份列表。")
    {
    }
}
