using Orbit.Client.Snapshots;

namespace Orbit.Extensions;

/// <summary>宿主连接 Orbit 的设置。默认从 OrbitClient 配置节读取，可在代码中覆盖。</summary>
/// <remarks>配置节不使用 Orbit 前缀，避免与服务端自身的 Orbit__ 环境变量混淆。</remarks>
public sealed class OrbitOptions
{
    /// <summary>读取连接设置的配置节名称。环境变量写作 OrbitClient__Password。</summary>
    public const string SectionName = "OrbitClient";

    /// <summary>同一集群的 HTTP(S) 根地址，至少一个。</summary>
    public IList<Uri> Endpoints { get; } = new List<Uri>();

    /// <summary>应用使用的账号名，与密码同时提供。</summary>
    public string? Username { get; set; }

    /// <summary>账号的密码，应从环境变量或机密存储注入。</summary>
    public string? Password { get; set; }

    /// <summary>期望的服务端集群标识。生产环境应提供，启用本地快照时必填。</summary>
    public string? ClusterId { get; set; }

    /// <summary>灰度分桶使用的稳定标识。标识和标签都省略时只读取正式版。</summary>
    public string? ClientId { get; set; }

    /// <summary>应用所在地域、环境等标签，用于命中按标签灰度的配置。环境变量写作 OrbitClient__Labels__region。</summary>
    public IDictionary<string, string> Labels { get; } = new Dictionary<string, string>();

    /// <summary>应用中心编码，用于在订阅目录中定位此应用。</summary>
    public string? AppId { get; set; }

    /// <summary>配置和注册共用的命名空间，通常按环境区分。</summary>
    public string NamespaceId { get; set; } = "public";

    /// <summary>配置和注册的默认分组。</summary>
    public string Group { get; set; } = "DEFAULT_GROUP";

    /// <summary>一次 HTTP 往返的时限。订阅只在建立连接时受此限制。</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>启用后，注册中心暂时不可用时可以用本地加密快照启动。默认不落盘。</summary>
    public SnapshotOptions? Snapshots { get; set; }

    /// <summary>推空保护。开启后，订阅的实例列表突然变空时继续使用最后一份，直到出现新的实例。默认关闭。</summary>
    /// <remarks>整个服务确实下线后，调用方会继续访问旧地址，直到重启。</remarks>
    public bool EmptyProtection { get; set; }

    /// <summary>
    /// 本地应急文件的路径，默认不使用。Orbit 不可用时，运维在文件中写入服务地址和配置并打开开关，应用不用重启就改用其中的内容。
    /// </summary>
    /// <remarks>文件可以暂时不存在。启动时文件已经存在但内容无效，会终止启动。</remarks>
    public string? OverrideFile { get; set; }

    /// <summary>自定义证书或代理时使用的消息处理器，由宿主释放。必须关闭自动重定向。</summary>
    public HttpMessageHandler? Handler { get; set; }
}
