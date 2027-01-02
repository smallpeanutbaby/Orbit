using Microsoft.AspNetCore.Authentication;
using Orbit.Application.Streaming;
using Orbit.Domain.Identity;

namespace Orbit.Http.Streaming;

/// <summary>长连接不能永久沿用首次请求的身份快照。每次发出数据前重新解析凭据，并按目标核对授权。</summary>
internal sealed class StreamAccess(HttpRequest request, Func<Permissions, bool> check)
{
    // 进入接口前已经核对过一次身份和目标授权，之后只需确认账号版本没有变化。
    private AuthenticatedAccount? _verified = request.HttpContext.Items[typeof(AuthenticatedAccount)] as AuthenticatedAccount;

    /// <summary>最近一次通过核对的动态账号。固定角色和未启用认证时为空，无须查询数据库。</summary>
    internal string? Account => _verified?.Username is { } name && !RequestAuthenticator.IsBuiltIn(name) ? name : null;

    /// <summary>最近一次核对得到的授权，按模式订阅时用于筛选可见的名称。</summary>
    internal Permissions Permissions => _verified?.Permissions ?? request.Permissions();

    /// <summary>从数据库读取最新账号，撤销、轮换和授权编辑都会立即反映。</summary>
    private async Task<bool> Allowed(CancellationToken ct)
    {
        var context = request.HttpContext;
        var services = context.RequestServices;
        if (!services.GetRequiredService<ServerOptions>().Access.Enabled) return true;
        var auth = services.GetRequiredService<RequestAuthenticator>();
        var current = request.Headers.TryGetValue("Authorization", out var header)
            ? await auth.Header(header.ToString(), ct, duringOutage: true)
            : await TicketValid() ? await auth.Session(context) : null;
        _verified = current is not null && current.Username == request.Scope().Actor && check(current.Permissions) ? current : null;
        return _verified is not null;
    }

    /// <summary>交付内容前核对授权。大量连接同时等待时共用一次账号查询。</summary>
    internal async Task<bool> Current(CancellationToken ct) => Account is { } account
        ? await StillAllowed(await request.HttpContext.RequestServices.GetRequiredService<AccountVersions>().ReadAsync(account, ct), ct)
        : await Allowed(ct);

    /// <summary>空闲心跳使用成批读取的账号版本。版本未变时授权也没有变化，否则重新完整核对。</summary>
    internal async Task<bool> StillAllowed(string? version, CancellationToken ct) =>
        Account is not null && version == _verified!.Version
            ? request.Headers.ContainsKey("Authorization") || await TicketValid()
            : await Allowed(ct);

    private async Task<bool> TicketValid() =>
        (await request.HttpContext.AuthenticateAsync()).Properties?.ExpiresUtc is { } expiry && expiry > DateTimeOffset.UtcNow;
}
