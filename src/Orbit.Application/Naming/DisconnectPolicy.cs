namespace Orbit.Application.Naming;

/// <summary>实例的连接断开后怎样处理。</summary>
/// <param name="grace">启动时设置的等待时间。</param>
public sealed class DisconnectPolicy(TimeSpan grace)
{
    private long _grace = grace.Ticks;

    /// <summary>等待客户端重新连接的时间，可以在运行中修改。为零时不提前移除，实例仍按租约过期。</summary>
    public TimeSpan Grace
    {
        get => new(Interlocked.Read(ref _grace));
        set => Interlocked.Exchange(ref _grace, value.Ticks);
    }
}
