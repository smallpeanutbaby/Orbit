using Orbit.Domain.Applications;
using Orbit.Domain.Common;

namespace Orbit.Domain.Streaming;

/// <summary>可选的应用编码和灰度标识由客户端报告，仅作展示和分桶，不能替代账号授权。</summary>
public sealed record StreamClient
{
    /// <summary>应用中心的应用编码。允许未纳管应用省略。</summary>
    public string? AppId { get; }

    /// <summary>标识客户端，配置推送与单键读取按同一标识判断灰度。</summary>
    public string? ClientId { get; }

    /// <summary>应用编码和应用中心使用相同的字符集。禁止将换行等控制字符写入订阅目录。</summary>
    public StreamClient(string? appId, string? clientId)
    {
        AppId = appId?.Trim();
        ClientId = clientId?.Trim();
        if (AppId is not null) ManagedApplication.CheckCode(AppId);
        if (ClientId is not null && (ClientId.Length is 0 or > 200 || ClientId.Any(char.IsControl)))
            throw Fault.Invalid("clientId 须为 1 到 200 个非控制字符。");
    }
}
