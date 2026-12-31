namespace Orbit.Client.Services;

/// <summary>管理员为服务保存的设置。服务还没有实例时也可以保存。</summary>
/// <param name="Service">业务服务名。</param>
/// <param name="ProtectThreshold">
/// 保护阈值，0 到 1。健康实例的占比低于阈值时，查询可用实例也会返回不健康的实例。为 0 时不保护。
/// </param>
/// <param name="NamespaceId">命名空间。</param>
/// <param name="Group">服务分组。</param>
/// <param name="Description">用途说明，最长 400 个字符。</param>
public sealed record ServiceSettings(string Service, double ProtectThreshold = 0,
    string NamespaceId = "public", string Group = "DEFAULT_GROUP", string Description = "");
