using Orbit.Domain.Configuration;

namespace Orbit.Application.Abstractions;

/// <summary>区分当前值、可恢复历史和监听所需的当前修订号。</summary>
public interface IConfigQueries
{
    /// <summary>只查当前版本，未发布或已删除时返回 null。</summary>
    Task<ConfigVersion?> Config(ConfigKey key);

    /// <summary>读取命名空间全部当前配置，包含正文。</summary>
    Task<List<ConfigVersion>> Configs(string ns);

    /// <summary>按版本号降序列出保留的正文版本，略过删除标记。</summary>
    Task<List<ConfigVersion>> History(ConfigKey key);

    /// <summary>批量取当前修订号，未发布或已删除的键按 0 处理。</summary>
    Task<Dictionary<ConfigKey, long>> Revisions(ConfigKey[] keys);
}
