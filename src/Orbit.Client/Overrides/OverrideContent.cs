using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Orbit.Client.Configuration;
using Orbit.Client.Services;
using Orbit.Client.Snapshots;

namespace Orbit.Client.Overrides;

/// <summary>本地应急文件的内容。各语言的 SDK 使用相同的格式和默认值。</summary>
internal sealed class OverrideContent
{
    // 修订号由内容计算，内容改变时随之改变。取值大于服务端分配的修订号，也能在 JavaScript 中精确表示。
    private const long FirstRevision = 1L << 52;

    /// <summary>文件不存在，或者没有打开开关。</summary>
    internal static readonly OverrideContent None = new();
    private readonly Dictionary<(string NamespaceId, string Group, string Service), ServiceInstance[]> _services = [];
    private readonly Dictionary<(string NamespaceId, string Group, string Key), ConfigSnapshot> _configs = [];
    private readonly DateTimeOffset _loadedAt = DateTimeOffset.UtcNow;

    internal bool Active { get; private init; }
    internal int ServiceCount => _services.Count;
    internal int ConfigCount => _configs.Count;

    /// <exception cref="InvalidDataException">内容不符合格式，消息指出位置，不包含正文。</exception>
    internal static OverrideContent Parse(byte[] data)
    {
        ReadOnlyMemory<byte> text = data.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? data.AsMemory(Encoding.UTF8.Preamble.Length) : data;
        JsonDocument document;
        try { document = JsonDocument.Parse(text); }
        catch (JsonException ex) { throw new InvalidDataException($"本地应急文件不是有效的 JSON，第 {ex.LineNumber + 1} 行附近有误。"); }
        using (document)
        {
            var root = document.RootElement;
            Require(root.ValueKind == JsonValueKind.Object, "根节点", "必须是对象");
            var active = false;
            if (Find(root, "enabled") is { } flag)
            {
                Require(flag.ValueKind is JsonValueKind.True or JsonValueKind.False, "enabled", "必须是 true 或 false");
                active = flag.GetBoolean();
            }
            // 开关关闭时也检查全部内容，提前发现错误，不必等到故障时才知道文件不能使用。
            var content = new OverrideContent { Active = active };
            foreach (var (item, at) in Items(root, "services", "")) content.AddService(item, at);
            foreach (var (item, at) in Items(root, "configs", "")) content.AddConfig(item, at);
            return active ? content : None;
        }
    }

    private void AddService(JsonElement item, string at)
    {
        var (ns, group, service) = (Text(item, "namespaceId", at, "public"), Text(item, "group", at, "DEFAULT_GROUP"), Text(item, "service", at));
        Require(Find(item, "instances") is not null, at + ".instances", "不能省略，没有可用的实例时写空数组");
        var instances = Items(item, "instances", at + ".").Select(row => Instance(row.Item, row.At, ns, group, service)).ToArray();
        Require(_services.TryAdd((ns, group, service), instances), at, $"与前面的服务 {service} 重复");
    }

    private static ServiceInstance Instance(JsonElement item, string at, string ns, string group, string service)
    {
        var ip = Text(item, "ip", at);
        var port = Find(item, "port") is { ValueKind: JsonValueKind.Number } number && number.TryGetInt32(out var parsed) ? parsed : 0;
        Require(port is > 0 and <= 65535, at + ".port", "必须是 1 到 65535 的整数");
        var weight = Find(item, "weight") is not { } value ? 1 : value.ValueKind == JsonValueKind.Number ? value.GetDouble() : -1;
        Require(weight >= 0 && double.IsFinite(weight), at + ".weight", "必须是不小于零的数字");
        var zone = Text(item, "zone", at, "DEFAULT");
        var metadata = new SortedDictionary<string, string>(StringComparer.Ordinal);
        if (Find(item, "metadata") is { } entries)
        {
            Require(entries.ValueKind == JsonValueKind.Object && entries.EnumerateObject().All(entry => entry.Value.ValueKind == JsonValueKind.String),
                at + ".metadata", "必须是值为字符串的对象");
            foreach (var entry in entries.EnumerateObject()) metadata[entry.Name] = entry.Value.GetString()!;
        }
        var tag = Hash(JsonSerializer.Serialize(new { zone, ip, port, weight, metadata }));
        return new(ns, group, service, zone, ip, port, weight, true, true, false, metadata, 0, "local-" + Convert.ToHexStringLower(tag));
    }

    private void AddConfig(JsonElement item, string at)
    {
        var (ns, group, key) = (Text(item, "namespaceId", at, "public"), Text(item, "group", at, "DEFAULT_GROUP"), Text(item, "key", at));
        var content = Find(item, "content");
        Require(content is not null, at + ".content", "不能省略");
        // JSON 配置可以直接写成对象或数组，不必转义成字符串。
        var nested = content!.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array;
        Require(nested || content.Value.ValueKind == JsonValueKind.String, at + ".content", "必须是字符串、对象或数组");
        Require(nested || Find(item, "format") is not null, at + ".format", "不能省略，须与 Orbit 中的格式相同");
        var format = Text(item, "format", at, "json");
        Require(!nested || format == "json", at + ".format", "在 content 为对象或数组时只能是 json");
        var text = nested ? content.Value.GetRawText() : content.Value.GetString()!;
        var revision = FirstRevision + (BinaryPrimitives.ReadInt64BigEndian(Hash(format + "\n" + text)) >>> 16);
        Require(_configs.TryAdd((ns, group, key), new(ns, group, key, format, text, revision, 0) { IsLocal = true }), at, $"与前面的配置 {key} 重复");
    }

    /// <summary>文件中的配置，没有列出时为空。</summary>
    internal ConfigSnapshot? Config(ConfigKey key) => _configs.GetValueOrDefault((key.NamespaceId.Trim(), key.Group.Trim(), key.Key.Trim()));

    /// <summary>文件中名称符合模式的全部配置。</summary>
    internal IEnumerable<ConfigSnapshot> Configs(string ns, string group, string pattern) =>
        _configs.Where(item => item.Key.NamespaceId == ns && item.Key.Group == group && Matches(pattern, item.Key.Key)).Select(item => item.Value);

    /// <summary>文件中的实例，没有列出此服务时为空。</summary>
    internal ReadResult<IReadOnlyList<ServiceInstance>>? Service(string service, string ns, string group, IReadOnlyCollection<string>? zones,
        bool availableOnly) =>
        _services.TryGetValue((ns, group, service), out var items)
            ? new(Select(items, zones, availableOnly), _loadedAt, false) { IsLocal = true } : null;

    /// <summary>文件中名称符合模式的全部服务。</summary>
    internal Dictionary<string, IReadOnlyList<ServiceInstance>> Services(string pattern, string ns, string group,
        IReadOnlyCollection<string>? zones, bool availableOnly) =>
        _services.Where(item => item.Key.NamespaceId == ns && item.Key.Group == group && Matches(pattern, item.Key.Service))
            .ToDictionary(item => item.Key.Service, item => Select(item.Value, zones, availableOnly), StringComparer.Ordinal);

    private static IReadOnlyList<ServiceInstance> Select(ServiceInstance[] items, IReadOnlyCollection<string>? zones, bool availableOnly) =>
        [.. items.Where(item => (zones is not { Count: > 0 } || zones.Contains(item.Zone)) && (!availableOnly || item.Weight > 0))];

    // 与服务端的规则相同，只有星号有特殊含义。
    private static bool Matches(string pattern, string name) =>
        Regex.IsMatch(name, @"\A" + string.Join(".*", pattern.Split('*').Select(Regex.Escape)) + @"\z", RegexOptions.Singleline | RegexOptions.NonBacktracking);

    private static byte[] Hash(string text) => SHA256.HashData(Encoding.UTF8.GetBytes(text));

    private static JsonElement? Find(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? value : null;

    private static IEnumerable<(JsonElement Item, string At)> Items(JsonElement parent, string name, string prefix)
    {
        if (Find(parent, name) is not { } list) yield break;
        Require(list.ValueKind == JsonValueKind.Array, prefix + name, "必须是数组");
        var index = 0;
        foreach (var item in list.EnumerateArray())
        {
            var at = $"{prefix}{name}[{index++}]";
            Require(item.ValueKind == JsonValueKind.Object, at, "必须是对象");
            yield return (item, at);
        }
    }

    private static string Text(JsonElement item, string name, string at, string? missing = null)
    {
        var value = Find(item, name);
        if (value is null && missing is not null) return missing;
        var text = value is { ValueKind: JsonValueKind.String } ? value.Value.GetString()!.Trim() : "";
        Require(text.Length > 0, $"{at}.{name}", "必须是非空字符串");
        return text;
    }

    private static void Require(bool valid, string at, string rule)
    {
        if (!valid) throw new InvalidDataException($"本地应急文件的 {at} {rule}。");
    }
}
