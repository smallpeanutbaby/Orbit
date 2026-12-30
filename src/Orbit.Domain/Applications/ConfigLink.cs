using Orbit.Domain.Configuration;

namespace Orbit.Domain.Applications;

/// <summary>应用声明使用的配置。同一配置可供多个应用使用，关联本身不授予读取权限。</summary>
public sealed record ConfigLink(string Group, string Key)
{
    /// <summary>还原配置中心的完整键，以便逐项核对元数据和发布权限。</summary>
    public ConfigKey Address(string ns) => new(ns, Group, Key);
}
