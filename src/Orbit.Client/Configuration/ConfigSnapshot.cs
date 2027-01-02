using System.Text.Json.Serialization;

namespace Orbit.Client.Configuration;

/// <summary>一次配置读取或发布返回的完整版本。更新和删除时使用此处的修订号检查并发修改。</summary>
/// <param name="NamespaceId">命名空间。</param>
/// <param name="Group">分组。</param>
/// <param name="Key">配置键名。</param>
/// <param name="Format">配置格式。</param>
/// <param name="Content">配置正文，可能包含敏感值。</param>
/// <param name="Revision">服务端分配的正修订号。</param>
/// <param name="ModifiedAt">最后修改时间，Unix 毫秒。</param>
public sealed record ConfigSnapshot(
    string NamespaceId, string Group, string Key, string Format, string Content, long Revision, long ModifiedAt)
{
    /// <summary>
    /// 服务端数据库中断、由节点内存中的副本响应时，为副本最后一次与数据库核对的时间。读到当前值时为空。
    /// </summary>
    [JsonIgnore]
    public DateTimeOffset? CapturedAt { get; init; }

    /// <summary>为 true 表示内容来自本地应急文件。修订号由内容计算，不能用于更新或删除。</summary>
    [JsonIgnore]
    public bool IsLocal { get; init; }

    // 拒绝来源不匹配或版本无效的响应，避免后续条件写入使用了错误的版本。
    internal void Verify(ConfigKey requested)
    {
        // 服务端统一去除标识首尾空白，比较时采用相同规则，避免已提交的写入被误判为失败。
        if (Revision <= 0 || Key != requested.Key.Trim() || Group != requested.Group.Trim() ||
            NamespaceId != requested.NamespaceId.Trim())
            throw new InvalidDataException("服务端返回的配置键或版本与请求不符。");
    }

    /// <summary>摘要仅显示修订号，避免格式化日志时意外输出正文。</summary>
    public override string ToString() => $"ConfigSnapshot {{ Revision = {Revision} }}";
}
