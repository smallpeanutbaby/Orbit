using System.Globalization;
using System.Net;
using System.Text.Encodings.Web;
using System.Text.Json;
using Orbit.Domain.Common;

namespace Orbit.Domain.Configuration;

/// <summary>灰度指定的客户端。来源地址或标签任一命中即可，同时列出多个标签名时须全部满足。</summary>
public sealed class CanaryTargets : IEquatable<CanaryTargets>
{
    private const int MaxItems = 100;
    private const int MaxLength = 8000;

    // 中文标签按原样保存，便于在数据库中直接核对。
    private static readonly JsonSerializerOptions Storage =
        new(JsonSerializerDefaults.Web) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly IPNetwork[] _networks;
    private readonly string _text;

    /// <summary>IP 地址或 CIDR 网段。</summary>
    public IReadOnlyList<string> Ips { get; }

    /// <summary>标签名与可接受的取值。</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> Labels { get; }

    private CanaryTargets(string[] ips, IPNetwork[] networks, SortedDictionary<string, IReadOnlyList<string>> labels)
    {
        (Ips, _networks, Labels) = (ips, networks, labels);
        _text = JsonSerializer.Serialize(new { ips, labels }, Storage);
        if (_text.Length > MaxLength) throw Fault.Invalid("灰度指定的地址和标签过多。");
    }

    /// <summary>校验并统一写法。两项都为空时返回 null，表示只按百分比灰度。</summary>
    public static CanaryTargets? Create(IReadOnlyCollection<string?>? ips, IReadOnlyDictionary<string, string?[]?>? labels)
    {
        if (ips is not { Count: > 0 } && labels is not { Count: > 0 }) return null;
        if (ips?.Count > MaxItems || labels?.Count > ClientLabels.MaxCount || labels?.Values.Any(v => v?.Length > MaxItems) == true)
            throw Fault.Invalid($"最多指定 {MaxItems} 个地址和 {ClientLabels.MaxCount} 个标签名，每个标签名最多 {MaxItems} 个值。");
        var networks = (ips ?? []).Select(Network).Distinct().ToArray();
        var rules = new SortedDictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var (name, values) in labels ?? new Dictionary<string, string?[]?>())
        {
            if (values is not { Length: > 0 }) throw Fault.Invalid("每个标签名至少需要一个值。");
            string[] accepted = [.. values.Select(ClientLabels.Check).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
            if (!rules.TryAdd(ClientLabels.Check(name), accepted)) throw Fault.Invalid("标签名不能重复。");
        }
        return new([.. networks.Select(Display)], networks, rules);
    }

    /// <summary>还原数据库中的规则。</summary>
    public static CanaryTargets? Parse(string? text)
    {
        if (text is null) return null;
        var stored = JsonSerializer.Deserialize<Stored>(text, Storage) ?? throw new InvalidDataException("灰度规则为空。");
        return Create(stored.Ips, stored.Labels);
    }

    /// <summary>来源地址或标签命中。</summary>
    internal bool Matches(ConfigReader reader) =>
        reader.Address is { } address && _networks.Length > 0 && Contains(address) ||
        Labels.Count > 0 && Labels.All(rule => reader.Labels.Has(rule.Key, rule.Value));

    private bool Contains(IPAddress address)
    {
        // 双栈监听时 IPv4 客户端显示为映射地址，还原后才能与 IPv4 网段比较。
        var source = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        return _networks.Any(network => network.Contains(source));
    }

    private static IPNetwork Network(string? value)
    {
        var parts = (value?.Trim() ?? "").Split('/');
        // 解析器会把 10 或 010.0.0.1 当成其他写法的地址，只接受能原样还原的点分格式。
        if (parts.Length <= 2 && IPAddress.TryParse(parts[0], out var address) &&
            (parts[0].Contains(':') || address.ToString() == parts[0]))
        {
            if (parts.Length == 1 && address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
            var bits = address.GetAddressBytes().Length * 8;
            if (parts.Length == 1) return new(address, bits);
            // 地址须是网段的起始地址，避免把 10.0.0.1/24 误当成一台机器。
            if (int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var prefix) && prefix <= bits &&
                IPNetwork.TryParse($"{address}/{prefix}", out var network) && network.BaseAddress.Equals(address)) return network;
        }
        throw Fault.Invalid("指定的地址须为 IP 或 CIDR 网段，例如 10.0.1.8 或 10.0.3.0/24。");
    }

    private static string Display(IPNetwork network) =>
        network.PrefixLength == network.BaseAddress.GetAddressBytes().Length * 8
            ? network.BaseAddress.ToString() : network.ToString();

    /// <summary>数据库保存和加密校验使用的固定写法，相同规则的结果相同。</summary>
    public override string ToString() => _text;

    /// <inheritdoc />
    public bool Equals(CanaryTargets? other) => other?._text == _text;

    /// <inheritdoc />
    public override bool Equals(object? obj) => Equals(obj as CanaryTargets);

    /// <inheritdoc />
    public override int GetHashCode() => _text.GetHashCode(StringComparison.Ordinal);

    private sealed record Stored(string[]? Ips, Dictionary<string, string?[]?>? Labels);
}
