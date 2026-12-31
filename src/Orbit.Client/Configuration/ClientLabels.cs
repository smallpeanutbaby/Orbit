namespace Orbit.Client.Configuration;

/// <summary>随读取和监听发送的标签。固定顺序，使同一组标签得到相同的请求路径和本地快照。</summary>
internal sealed class ClientLabels
{
    private readonly SortedDictionary<string, string> _values = new(StringComparer.Ordinal);

    internal ClientLabels(IEnumerable<KeyValuePair<string, string>>? labels)
    {
        foreach (var (name, value) in labels ?? [])
            if (!_values.TryAdd(Check(name), Check(value))) throw new ArgumentException("标签名不能重复。", nameof(labels));
        if (_values.Count > 16) throw new ArgumentException("标签最多 16 个。", nameof(labels));
    }

    /// <summary>JSON 请求中的写法，没有标签时省略该字段。</summary>
    internal IReadOnlyDictionary<string, string>? Values => _values.Count == 0 ? null : _values;

    /// <summary>查询串中的写法，例如 env=test,region=hz。</summary>
    internal string? Text => _values.Count == 0 ? null : string.Join(',', _values.Select(pair => pair.Key + "=" + pair.Value));

    // 与服务端规则一致，启动时即可发现写错的标签。
    private static string Check(string? value)
    {
        var text = value?.Trim();
        if (string.IsNullOrEmpty(text) || text.Length > 64 || text.Any(c => char.IsControl(c) || c is ',' or '='))
            throw new ArgumentException("标签名和值应为 1 到 64 个字符，不能含逗号、等号或控制字符。", nameof(value));
        return text;
    }
}
