using Orbit.Domain.Common;

namespace Orbit.Domain.Configuration;

/// <summary>概览和查找接口使用的配置摘要。已删除配置显示删除标记的修订号和时间。</summary>
/// <param name="NamespaceId">命名空间。</param>
/// <param name="Group">分组。</param>
/// <param name="Key">配置键。</param>
/// <param name="Format">正文格式。</param>
/// <param name="Revision">修订号。</param>
/// <param name="ModifiedAt">发布或删除的 Unix 毫秒时间。</param>
/// <param name="Description">用途说明，没有填写时为空字符串。</param>
/// <param name="Match">按正文搜索时的第一处匹配，其他查询为 null。</param>
public sealed record ConfigMetadata(string NamespaceId, string Group, string Key, string Format, long Revision, long ModifiedAt,
    string Description = "", ConfigMatch? Match = null)
{
    /// <summary>整理并校验说明。空白表示没有说明。</summary>
    public static string CheckDescription(string? description)
    {
        var text = description?.Trim() ?? "";
        if (text.Length > 400 || text.Contains('\0')) throw Fault.Invalid("配置说明最长 400 个字符，不能包含空字符。");
        return text;
    }
}
