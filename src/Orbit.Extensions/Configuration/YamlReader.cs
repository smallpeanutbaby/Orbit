using System.Globalization;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Orbit.Extensions.Configuration;

/// <summary>把单个 YAML 文档展开为配置键，支持锚点和合并键。空值规则与 JSON 配置源一致。</summary>
internal sealed class YamlReader
{
    // 别名可以让很短的正文展开出海量节点，也可能形成循环引用。
    private const int MaxDepth = 64;
    private const int MaxNodes = 100_000;
    private readonly Dictionary<string, string?> _data = new(StringComparer.OrdinalIgnoreCase);
    private int _nodes;

    internal static IDictionary<string, string?> Parse(string content)
    {
        var stream = new YamlStream();
        stream.Load(new YamlGuard(new Parser(new StringReader(content))));
        var reader = new YamlReader();
        if (stream.Documents.Count == 0) return reader._data;
        if (stream.Documents.Count > 1 || stream.Documents[0].RootNode is not YamlMappingNode root)
            throw new FormatException("YAML 须为单个文档，根节点须为映射。");
        reader.Visit(root, "", 0);
        return reader._data;
    }

    private void Visit(YamlNode node, string path, int depth)
    {
        Count(depth);
        switch (node)
        {
            case YamlMappingNode map:
                var fields = new Dictionary<string, YamlNode>(StringComparer.OrdinalIgnoreCase);
                Collect(map, fields, depth);
                if (fields.Count == 0 && path.Length != 0) Add(path, null);
                foreach (var (name, value) in fields) Visit(value, Join(path, name), depth + 1);
                break;
            case YamlSequenceNode list:
                if (list.Children.Count == 0) Add(path, "");
                for (var i = 0; i < list.Children.Count; i++)
                    Visit(list.Children[i], Join(path, i.ToString(CultureInfo.InvariantCulture)), depth + 1);
                break;
            case YamlScalarNode scalar:
                Add(path, IsNull(scalar) ? null : scalar.Value);
                break;
            default:
                throw new FormatException("YAML 包含无法解析的节点。");
        }
    }

    // 当前映射的键优先，其次是合并列表中靠前的映射，因此先收集自身的键。
    private void Collect(YamlMappingNode map, Dictionary<string, YamlNode> fields, int depth)
    {
        Count(depth);
        var own = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var merges = new List<YamlNode>();
        foreach (var (key, value) in map.Children)
        {
            if (key is not YamlScalarNode { Value.Length: > 0 } scalar) throw new FormatException("YAML 键须为非空标量。");
            if (scalar is { Style: ScalarStyle.Plain, Value: "<<" })
                merges.AddRange(value is YamlSequenceNode list ? list.Children : [value]);
            else if (own.Add(scalar.Value)) fields.TryAdd(scalar.Value, value);
            else throw new FormatException("YAML 键名重复。");
        }
        foreach (var merge in merges)
            Collect(merge as YamlMappingNode ?? throw new FormatException("合并键须引用映射。"), fields, depth + 1);
    }

    private void Count(int depth)
    {
        if (depth > MaxDepth || ++_nodes > MaxNodes) throw new FormatException("YAML 嵌套过深或展开后过大。");
    }

    private void Add(string path, string? value)
    {
        if (!_data.TryAdd(path, value)) throw new FormatException("YAML 键名重复。");
    }

    private static string Join(string path, string name) => path.Length == 0 ? name : $"{path}:{name}";

    // 带引号的 "null" 是普通字符串。
    private static bool IsNull(YamlScalarNode scalar) =>
        scalar is { Style: ScalarStyle.Plain, Value: null or "" or "~" or "null" or "Null" or "NULL" };
}
