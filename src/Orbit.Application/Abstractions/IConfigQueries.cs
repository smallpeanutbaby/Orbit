using Orbit.Domain.Configuration;
using Orbit.Application.Configuration;

namespace Orbit.Application.Abstractions;

/// <summary>区分当前值、可恢复历史和监听所需的当前修订号。</summary>
public interface IConfigQueries
{
    /// <summary>只查当前版本，未发布或已删除时返回 null。</summary>
    Task<ConfigVersion?> Config(ConfigKey key);

    /// <summary>批量读取正式版，未发布或已删除的键不出现在结果中。</summary>
    Task<List<ConfigVersion>> Configs(ConfigKey[] keys);

    /// <summary>列出存在正式版配置的命名空间。</summary>
    Task<List<string>> ConfigNamespaces();

    /// <summary>概览仅取当前配置元数据，不载入配置正文。</summary>
    Task<List<ConfigMetadata>> ConfigMetadata(string ns);

    /// <summary>在数据库按可见范围分页查询配置。</summary>
    Task<ConfigPage> FindConfigs(ConfigFilter filter);

    /// <summary>仅导出拥有正文权限的稳定版配置，在数据库中先授权再分页。</summary>
    Task<ExportPage> ExportConfigs(ConfigFilter filter);

    /// <summary>读取一个配置的说明，没有填写时返回空字符串。</summary>
    Task<string> ConfigDescription(ConfigKey key);

    /// <summary>按版本号降序列出保留的正文版本，略过删除标记。</summary>
    Task<List<ConfigVersion>> History(ConfigKey key);

    /// <summary>批量取当前修订号，未发布或已删除的键按 0 处理。</summary>
    Task<Dictionary<ConfigKey, long>> Revisions(ConfigKey[] keys);

    /// <summary>取同一分组内以指定内容开头的全部配置的当前修订号，空字符串表示整个分组。不含已删除的键。</summary>
    Task<Dictionary<ConfigKey, long>> RevisionsByPrefix(string ns, string group, string prefix);

    /// <summary>只读取已持久化的限额，未启用的空间返回空。</summary>
    Task<ConfigQuota?> Quota(string ns);

    /// <summary>同时报告上限和用量，包含未设置限额的空间。</summary>
    Task<ConfigQuota> MeasureQuota(string ns);
}
