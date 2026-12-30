using System.Globalization;
using System.Text;

namespace Orbit.Extensions.Configuration;

/// <summary>解析 Java Properties 文本。键中的点号转换为 .NET 配置层级，写作 \. 时保留为点号。</summary>
internal static class PropertiesReader
{
    private static readonly char[] Blank = [' ', '\t', '\f'];

    internal static IDictionary<string, string?> Parse(string content)
    {
        var data = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        using var input = new StringReader(content);
        while (input.ReadLine() is { } line)
        {
            line = line.TrimStart(Blank);
            if (line is [] or ['#' or '!', ..]) continue;
            while (Continues(line)) line = line[..^1] + input.ReadLine()?.TrimStart(Blank);

            // 键在第一个未转义的等号、冒号或空白处结束。分隔符两侧的空白不属于键或值。
            var end = 0;
            while (end < line.Length && line[end] is not ('=' or ':' or ' ' or '\t' or '\f'))
                end += line[end] == '\\' ? 2 : 1;
            var value = line[end..].TrimStart(Blank);
            if (value is ['=' or ':', ..]) value = value[1..].TrimStart(Blank);
            var key = Unescape(line[..end], separator: ':');
            if (key.Length == 0) throw new FormatException("Properties 键不能为空。");
            // 与 Java 一致，重复的键以最后一次为准。
            data[key] = Unescape(value, separator: '.');
        }
        return data;
    }

    // 行尾有奇数个反斜线时，下一行是当前行的延续。
    private static bool Continues(string line) => (line.Length - line.TrimEnd('\\').Length) % 2 != 0;

    private static string Unescape(string text, char separator)
    {
        var result = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] != '\\')
            {
                result.Append(text[i] == '.' ? separator : text[i]);
                continue;
            }
            // 续行处理后，反斜线后面一定还有字符。
            var escaped = text[++i];
            if (escaped == 'u')
            {
                if (i + 4 >= text.Length || !ushort.TryParse(text.AsSpan(i + 1, 4), NumberStyles.AllowHexSpecifier,
                    CultureInfo.InvariantCulture, out var code)) throw new FormatException("Properties Unicode 转义无效。");
                result.Append((char)code);
                i += 4;
            }
            else result.Append(escaped switch { 't' => '\t', 'n' => '\n', 'r' => '\r', 'f' => '\f', _ => escaped });
        }
        return result.ToString();
    }
}
