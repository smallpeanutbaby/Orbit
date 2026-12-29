using System.Text;
using Orbit.Domain.Common;

namespace Orbit.Domain.Configuration;

/// <summary>发布或删除意图。Content 为 null 表示删除，空字符串仍是合法的配置正文。</summary>
public sealed record Change(
    ConfigKey Key,
    string Format,
    string? Content,
    long? ExpectedRevision)
{
    /// <summary>先核对期望版本，再判断有无实际变化。返回 false 表示无需追加版本和审计。</summary>
    public bool ShouldApply(ConfigVersion? current)
    {
        if (ExpectedRevision < 0) throw Fault.Invalid("expectedRevision 须为非负整数。");
        // 缺少当前版本时按 0 比较，以便区分“只允许创建”和未指定条件的覆盖写。
        if (ExpectedRevision.HasValue && ExpectedRevision.Value != (current?.Revision ?? 0))
            throw Fault.Conflict("配置已变化，请刷新后再提交。");
        if (Content is null) return current is not null;
        if (Content.Contains('\0')) throw Fault.Invalid("配置不能含空字符。");
        // 按编码后的字节计数，同样的字符数在不同语言下占用的存储空间不同。
        if (Encoding.UTF8.GetByteCount(Content) > 262144)
            throw new Fault(Failure.TooLarge, "配置不能超过 256 KiB。");
        if (Format is not ("text" or "json" or "properties" or "yaml" or "xml" or "html"))
            throw Fault.Invalid("不支持此配置类型。");
        return current?.Content != Content || current.Format != Format;
    }
}
