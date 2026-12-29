namespace Orbit.Domain.Naming;

/// <summary>按连续成功和连续失败分别计数。未达到切换门槛时保留当前持久实例状态。</summary>
public sealed class HealthWindow
{
    private int _streak;

    /// <summary>达到门槛时返回目标状态，否则返回空。相反的结果会重新开始计数。</summary>
    public bool? Observe(bool success, int successes, int failures)
    {
        _streak = success ? Math.Min(successes, Math.Max(0, _streak) + 1)
                          : Math.Max(-failures, Math.Min(0, _streak) - 1);
        if (_streak >= successes) return true;
        return _streak <= -failures ? false : null;
    }
}
