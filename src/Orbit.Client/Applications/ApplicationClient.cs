using Orbit.Client.Http;

namespace Orbit.Client.Applications;

/// <summary>按当前身份查询应用和拓扑。只有管理员可以维护资料，写入不自动重试。</summary>
public sealed class ApplicationClient
{
    private readonly OrbitTransport _transport;

    internal ApplicationClient(OrbitTransport transport) => _transport = transport;

    /// <summary>列出当前身份可见的应用及依赖边，所有资源关联都已经过权限裁剪。</summary>
    public Task<ApplicationGraph> ListAsync(string namespaceId = "public", CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(namespaceId);
        return _transport.GetAsync<ApplicationGraph>(ApiRoute.Query(ApiRoute.Applications,
            ("namespaceId", namespaceId)), ct);
    }

    /// <summary>读取资料、实际资源和最近的发布申请。未授权查看的应用与不存在的应用均返回 404。</summary>
    public Task<ApplicationDetail> GetAsync(string code, string namespaceId = "public", CancellationToken ct = default) =>
        _transport.GetAsync<ApplicationDetail>(Path(code, namespaceId), ct);

    /// <summary>StateTag 为空时新建，否则整份替换。编辑时应基于管理员读取的完整资料修改，409 后重新读取。</summary>
    public Task<ApplicationInfo> SaveAsync(ApplicationInfo app, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(app);
        ValidateCode(app.Code);
        ArgumentException.ThrowIfNullOrWhiteSpace(app.NamespaceId);
        var body = new
        {
            app.Code, app.NamespaceId, app.Name, app.Owner, app.Team, app.Description, app.Version,
            app.Services, app.Configs, app.Accounts, app.DependsOn, expectedState = app.StateTag
        };
        return _transport.SendAsync<ApplicationInfo>(HttpMethod.Put, ApiRoute.Applications, body, ct);
    }

    /// <summary>按最近读取的并发标记删除资料，不删除相关业务资源。</summary>
    public Task DeleteAsync(ApplicationInfo app, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentException.ThrowIfNullOrWhiteSpace(app.StateTag);
        return _transport.DeleteAsync(Path(app.Code, app.NamespaceId, app.StateTag), ct);
    }

    private static string Path(string code, string ns, string? state = null)
    {
        ValidateCode(code);
        ArgumentException.ThrowIfNullOrWhiteSpace(ns);
        return ApiRoute.Query(ApiRoute.Applications + "/" + code, ("namespaceId", ns), ("expectedState", state));
    }

    // 订阅上报和目录查询复用同一编码规则。编码是单个路径段，不允许附带查询或片段。
    internal static void ValidateCode(string code)
    {
        static bool Alphanumeric(char c) => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c);
        if (code is not { Length: >= 1 and <= 64 } || !Alphanumeric(code[0]) ||
            code.Any(c => !Alphanumeric(c) && c is not ('-' or '_' or '.')))
            throw new ArgumentException("应用编码须符合应用中心的命名规则。", nameof(code));
    }
}
