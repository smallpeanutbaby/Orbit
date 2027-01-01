namespace Orbit.Domain.Common;

/// <summary>名称的匹配模式。星号匹配任意长度的字符，包括空字符，其余字符须完全相同并区分大小写。</summary>
public sealed class NamePattern
{
    private readonly string[] _parts;

    private NamePattern(string text) => (Text, _parts) = (text, text.Split('*'));

    /// <summary>调用方填写的模式。</summary>
    public string Text { get; }

    /// <summary>第一个星号之前的固定内容，供数据库缩小读取范围。</summary>
    public string Prefix => _parts[0];

    /// <summary>判断名称是否使用了模式。</summary>
    public static bool IsPattern(string name) => name.Contains('*');

    /// <summary>解析模式。没有星号时应直接订阅该名称，因此拒绝。</summary>
    public static NamePattern Parse(string text) => IsPattern(text) ? new(text)
        : throw Fault.Invalid("pattern 须包含星号，例如 order-*。订阅单个名称请直接填写名称。");

    /// <summary>名称是否符合模式。</summary>
    public bool Matches(string name)
    {
        string first = _parts[0], last = _parts[^1];
        if (name.Length < first.Length + last.Length || !name.StartsWith(first, StringComparison.Ordinal) ||
            !name.EndsWith(last, StringComparison.Ordinal)) return false;
        // 中间的各段依次取最靠前的位置，剩余部分最长，不需要回退重试。
        var rest = name.AsSpan(first.Length, name.Length - first.Length - last.Length);
        foreach (var part in _parts.AsSpan(1..^1))
        {
            var at = rest.IndexOf(part, StringComparison.Ordinal);
            if (at < 0) return false;
            rest = rest[(at + part.Length)..];
        }
        return true;
    }
}
