namespace Orbit.Client.Configuration;

/// <summary>一次监听返回的变化集合，等待超时时数组为空。</summary>
internal sealed record WatchResult(ConfigChange[] Changes);
