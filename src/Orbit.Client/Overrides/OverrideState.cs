namespace Orbit.Client.Overrides;

/// <summary>本地应急文件的状态。</summary>
/// <param name="Active">文件存在并且已经打开开关，其中的内容正在代替 Orbit 的内容。</param>
/// <param name="Services">文件中的服务数量，没有生效时为 0。</param>
/// <param name="Configs">文件中的配置数量，没有生效时为 0。</param>
/// <param name="Error">文件的新内容无法使用时为原因，此时保持原来的状态。</param>
public sealed record OverrideState(bool Active, int Services, int Configs, Exception? Error);
