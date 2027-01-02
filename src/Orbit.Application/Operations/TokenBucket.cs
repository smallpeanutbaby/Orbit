namespace Orbit.Application.Operations;

/// <summary>令牌桶，最多累积一秒的额度。速率由调用方每次传入，调整上限后立即生效。</summary>
internal sealed class TokenBucket
{
    private readonly Lock _gate = new();
    private double _tokens;

    /// <summary>最近一次使用的时间，用于清理不再活动的来源。</summary>
    internal DateTimeOffset Used { get; private set; }

    /// <summary>取得一次额度时返回零，否则返回还需等待的时间。</summary>
    internal TimeSpan Take(int rate, DateTimeOffset now)
    {
        lock (_gate)
        {
            // 系统时间可能回拨，此时不增加额度。首次使用时额度是满的。
            _tokens = Used == default ? rate : Math.Min(rate, _tokens + Math.Max(0, (now - Used).TotalSeconds) * rate);
            Used = now;
            if (_tokens < 1) return TimeSpan.FromSeconds((1 - _tokens) / rate);
            _tokens--;
            return TimeSpan.Zero;
        }
    }
}
