namespace Orbit.Client.Configuration;

/// <summary>一项待监听的配置及调用方已处理的修订号。</summary>
/// <param name="Address">配置的完整定位信息。</param>
/// <param name="Revision">已知版本。当前键不存在时使用 0。</param>
public sealed record ConfigCursor(ConfigKey Address, long Revision);
