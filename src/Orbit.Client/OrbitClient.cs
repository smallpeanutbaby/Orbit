using System.Text.Json;
using Orbit.Client.Applications;
using Orbit.Client.Configuration;
using Orbit.Client.Http;
using Orbit.Client.Overrides;
using Orbit.Client.Services;
using Orbit.Client.Snapshots;
using Orbit.Client.Subscriptions;

namespace Orbit.Client;

/// <summary>连接一个 Orbit 集群，服务发现和配置管理共用节点选择与身份验证。</summary>
public sealed class OrbitClient
{
    private readonly OrbitTransport _transport;

    /// <summary>查询和管理应用资料、依赖关系与关联资源。</summary>
    public ApplicationClient Applications { get; }

    /// <summary>服务注册、心跳、发现与管理。</summary>
    public ServiceClient Services { get; }

    /// <summary>管理员查询服务订阅者与配置监听者。</summary>
    public SubscriptionClient Subscriptions { get; }

    /// <summary>按版本发布、读取、删除、查询历史和监听配置。</summary>
    public ConfigClient Configs { get; }

    /// <summary>
    /// 推空保护，默认关闭。开启后，订阅的实例列表突然变空时继续使用最后一份，直到出现新的实例。
    /// 适用于服务订阅、<see cref="ServiceSelector"/>、HttpClient 集成以及 YARP、Ocelot 适配包，直接查询不受影响。
    /// </summary>
    /// <remarks>无法区分故障和有意下线。整个服务确实下线后，调用方会继续访问旧地址，直到重启。</remarks>
    public bool EmptyProtection
    {
        get => Services.EmptyProtection;
        init => Services.EmptyProtection = value;
    }

    /// <summary>
    /// 本地应急文件，默认不使用。Orbit 不可用或内容有误时，运维可以在文件中写入服务地址和配置并打开开关，应用不用重启就改用文件中的内容。
    /// 适用于配置和实例的读取与订阅，以及依赖它们的 HttpClient 集成和网关适配包。
    /// </summary>
    public OverrideFile? Overrides
    {
        get => Services.Overrides;
        init => Services.Overrides = Configs.Overrides = value;
    }

    /// <summary>创建长生命周期客户端。生产环境请提供期望集群标识以校验节点归属。</summary>
    /// <param name="http">由调用方管理连接池和释放。请关闭自动重定向与额外重试，并设置单次超时。</param>
    /// <param name="endpoints">HTTP(S) 根地址，不能带凭据、子路径、查询字符串或片段。</param>
    /// <param name="username">账号名，与密码同时提供。服务端默认要求提供账号和密码。</param>
    /// <param name="password">管理员签发给该账号的密码。更换密码后重新构造客户端。</param>
    /// <param name="expectedClusterId">发送业务请求前核对每个候选节点的本机集群。省略时信任给定地址列表。</param>
    /// <param name="snapshots">启用离线读取需要显式指定集群和本地快照策略。</param>
    /// <param name="clientId">灰度配置的稳定客户端标识，普通读取和监听共用。标识和标签都省略时仅读取正式版本。</param>
    /// <param name="appId">应用中心编码，供订阅者目录归属展示，不参与授权。</param>
    /// <param name="labels">应用所在地域、环境等标签，用于命中按标签灰度的配置，不参与授权。</param>
    /// <exception cref="ArgumentException">地址、账号、集群、标签或快照策略无效。</exception>
    public OrbitClient(HttpClient http, IEnumerable<Uri> endpoints, string? username = null, string? password = null,
        string? expectedClusterId = null, SnapshotOptions? snapshots = null, string? clientId = null,
        string? appId = null, IEnumerable<KeyValuePair<string, string>>? labels = null)
    {
        if (expectedClusterId is not null || snapshots is not null)
            ArgumentException.ThrowIfNullOrWhiteSpace(expectedClusterId);
        _transport = new(http, endpoints, username, password, expectedClusterId, snapshots);
        if (appId is not null) ApplicationClient.ValidateCode(appId);
        Applications = new(_transport);
        Subscriptions = new(_transport);
        Configs = new(_transport, clientId, appId, new ClientLabels(labels));
        Services = new(_transport, clientId?.Trim(), appId);
    }

    /// <summary>查询返回 JSON 的只读接口，例如首次注册前调用 /health 预选就绪节点。</summary>
    /// <param name="path">以单个 / 开头的路径，可附带已编码的查询字符串。</param>
    /// <param name="ct">覆盖所有节点尝试的取消令牌，调用方取消后立即停止切换。</param>
    /// <returns>响应正文的 JSON 根元素。</returns>
    /// <exception cref="ArgumentException">路径为空、指向其他主机或含有不允许的路径片段。</exception>
    /// <exception cref="OrbitException">服务端返回非成功状态码，无法继续切换节点。</exception>
    public Task<JsonElement> GetAsync(string path, CancellationToken ct = default) =>
        _transport.GetAsync<JsonElement>(path, ct);
}
