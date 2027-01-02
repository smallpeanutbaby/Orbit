namespace Orbit.Hosting;

/// <summary>把运行中修改的日志级别作为最后一个配置来源，框架随即按新的级别过滤。清空后恢复为其他来源的设置。</summary>
internal sealed class RuntimeLogLevels : ConfigurationProvider, IConfigurationSource
{
    /// <inheritdoc />
    public IConfigurationProvider Build(IConfigurationBuilder builder) => this;

    /// <summary>整体替换日志级别，为空时不再覆盖。</summary>
    internal void Replace(IReadOnlyDictionary<string, string>? levels)
    {
        Data = (levels ?? new Dictionary<string, string>()).ToDictionary(item => "Logging:LogLevel:" + item.Key, string? (item) => item.Value,
            StringComparer.OrdinalIgnoreCase);
        OnReload();
    }
}
