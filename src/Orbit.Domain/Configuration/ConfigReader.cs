using System.Net;

namespace Orbit.Domain.Configuration;

/// <summary>读取配置的客户端。来源地址由服务端取得，标识和标签由客户端声明。</summary>
public sealed record ConfigReader(string? ClientId, IPAddress? Address, ClientLabels Labels)
{
    /// <summary>控制台、脚本等未声明身份的读取，始终得到正式版。</summary>
    public static readonly ConfigReader Anonymous = new(null, null, ClientLabels.None);

    /// <summary>没有标识也没有标签时不参与灰度，避免运维在被选中的机器上误把候选版当成正式版编辑。</summary>
    public bool IsAnonymous => ClientId is null && Labels.Count == 0;
}
