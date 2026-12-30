namespace Orbit.Client.Applications;

/// <summary>应用的声明资料。新建时不设 StateTag，更新时通过 with 表达式保留读取到的并发标记和关联。</summary>
public sealed record ApplicationInfo(string Code, string Name, string Owner, string NamespaceId = "public")
{
    /// <summary>责任团队，供控制台筛选。</summary>
    public string Team { get; init; } = "";

    /// <summary>部署方维护的业务版本。</summary>
    public string Version { get; init; } = "";

    /// <summary>用途和运维说明，不应存放凭据。</summary>
    public string Description { get; init; } = "";

    /// <summary>本应用拥有的可见服务。</summary>
    public IReadOnlyList<ServiceLink> Services { get; init; } = [];

    /// <summary>本应用使用的可见配置。</summary>
    public IReadOnlyList<ConfigLink> Configs { get; init; } = [];

    /// <summary>本应用依赖的下游应用编码。</summary>
    public IReadOnlyList<string> DependsOn { get; init; } = [];

    /// <summary>关联的服务账号名。非管理员读取时为空。</summary>
    public IReadOnlyList<string> Accounts { get; init; } = [];

    /// <summary>每次提交生成的新标记，原样发送给编辑与删除接口以检测并发变更。</summary>
    public string? StateTag { get; init; }

    /// <summary>服务端记录的更新时间，Unix 毫秒。</summary>
    public long UpdatedAt { get; init; }
}
