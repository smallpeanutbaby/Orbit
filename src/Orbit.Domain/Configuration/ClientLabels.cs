using Orbit.Domain.Common;

namespace Orbit.Domain.Configuration;

/// <summary>客户端声明的标签，例如 region=hz。只用于选择灰度版本，不能替代账号授权。</summary>
public sealed class ClientLabels
{
    /// <summary>一个客户端最多携带的标签数。</summary>
    public const int MaxCount = 16;

    private const int MaxLength = 64;

    /// <summary>未声明任何标签。</summary>
    public static readonly ClientLabels None = new([]);

    private readonly Dictionary<string, string> _values;

    private ClientLabels(Dictionary<string, string> values) => _values = values;

    /// <summary>标签数量。</summary>
    public int Count => _values.Count;

    /// <summary>校验标签名和值，区分大小写。</summary>
    public static ClientLabels Create(IEnumerable<KeyValuePair<string, string?>>? labels)
    {
        if (labels is null) return None;
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, value) in labels)
            if (!values.TryAdd(Check(name), Check(value))) throw Fault.Invalid("标签名不能重复。");
        return values.Count switch
        {
            0 => None,
            > MaxCount => throw Fault.Invalid($"标签最多 {MaxCount} 个。"),
            _ => new(values)
        };
    }

    /// <summary>解析查询串中的写法，例如 region=hz,env=test。</summary>
    public static ClientLabels Parse(string? text) => string.IsNullOrWhiteSpace(text) ? None
        : Create(text.Split(',').Select(pair => pair.Split('=', 2) is [var name, var value]
            ? KeyValuePair.Create(name, (string?)value)
            : throw Fault.Invalid("标签写法为 名称=值，多个标签用逗号分隔。")));

    /// <summary>标签存在且取值在给定范围内。</summary>
    internal bool Has(string name, IReadOnlyList<string> accepted) =>
        _values.TryGetValue(name, out var value) && accepted.Contains(value, StringComparer.Ordinal);

    // 逗号和等号用于查询串分隔，不能出现在名称或值中。
    internal static string Check(string? value)
    {
        var text = value?.Trim();
        if (string.IsNullOrEmpty(text) || text.Length > MaxLength || text.Any(c => char.IsControl(c) || c is ',' or '='))
            throw Fault.Invalid($"标签名和值应为 1 到 {MaxLength} 个字符，不能含逗号、等号或控制字符。");
        return text;
    }
}
