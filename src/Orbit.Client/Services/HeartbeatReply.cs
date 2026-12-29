namespace Orbit.Client.Services;

/// <summary>本次续约成功后，服务端建议的下一次续约间隔。</summary>
internal sealed record HeartbeatReply(int IntervalMs);
