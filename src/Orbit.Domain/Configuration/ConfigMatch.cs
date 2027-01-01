namespace Orbit.Domain.Configuration;

/// <summary>按正文搜索时，配置中第一处匹配所在的行。</summary>
/// <param name="Line">从 1 开始的行号。</param>
/// <param name="Text">该行内容。行较长时只保留匹配位置附近的部分，省略处用省略号表示。</param>
public sealed record ConfigMatch(int Line, string Text)
{
    private const int MaxLength = 160;

    /// <summary>查找第一处匹配，区分大小写。没有找到时返回 null。</summary>
    public static ConfigMatch? Find(string content, string text)
    {
        var index = content.IndexOf(text, StringComparison.Ordinal);
        if (index < 0) return null;
        var before = content.AsSpan(0, index);
        var start = before.LastIndexOf('\n') + 1;
        var end = content.IndexOf('\n', index);
        var line = content.AsSpan(start, (end < 0 ? content.Length : end) - start);
        return new(before.Count('\n') + 1, Shorten(line, index - start, text.Length));
    }

    private static string Shorten(ReadOnlySpan<char> line, int at, int length)
    {
        if (line.Length <= MaxLength) return line.Trim().ToString();
        // 匹配内容放在中间，两侧保留相近的长度。截断不能拆开表情等由两个字符组成的文字。
        var from = Math.Clamp(at - (MaxLength - length) / 2, 0, line.Length - MaxLength);
        var to = from + MaxLength;
        if (from > 0 && char.IsLowSurrogate(line[from])) from++;
        if (to < line.Length && char.IsHighSurrogate(line[to - 1])) to--;
        return (from > 0 ? "…" : "") + line[from..to].Trim().ToString() + (to < line.Length ? "…" : "");
    }
}
