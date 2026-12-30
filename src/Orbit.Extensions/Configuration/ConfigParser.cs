using System.Text;
using System.Text.Json;
using System.Xml;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.Configuration.Xml;
using Orbit.Client.Configuration;
using YamlDotNet.Core;

namespace Orbit.Extensions.Configuration;

/// <summary>按服务端记录的格式把正文展开为 .NET 配置键。JSON 和 XML 沿用官方配置源的规则。</summary>
internal static class ConfigParser
{
    /// <exception cref="FormatException">正文无法表示为键值配置。异常信息不包含正文。</exception>
    internal static IDictionary<string, string?> Parse(ConfigSnapshot snapshot, string? section)
    {
        IDictionary<string, string?> values;
        try
        {
            values = snapshot.Format switch
            {
                "json" => JsonReader.Parse(snapshot.Content),
                "xml" => XmlStreamConfigurationProvider.Read(Encode(snapshot.Content), XmlDocumentDecryptor.Instance),
                "yaml" => YamlReader.Parse(snapshot.Content),
                "properties" => PropertiesReader.Parse(snapshot.Content),
                // 文本和 HTML 没有内部结构，整段正文作为一个值，以配置键名读取。
                _ => new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { [snapshot.Key] = snapshot.Content }
            };
        }
        catch (Exception ex) when (ex is FormatException or JsonException or XmlException or YamlException)
        {
            // 底层异常可能引用正文片段，只保留格式名称和常见原因。
            throw new FormatException($"无法将 {snapshot.Format} 正文展开为配置，根节点须为对象，键名不能重复。");
        }
        return section is null ? values : values.ToDictionary(item => $"{section}:{item.Key}", item => item.Value,
            StringComparer.OrdinalIgnoreCase);
    }

    private static MemoryStream Encode(string content) => new(Encoding.UTF8.GetBytes(content));

    // 官方解析器没有公开的静态入口，通过派生类取得解析结果。
    private sealed class JsonReader(JsonStreamConfigurationSource source) : JsonStreamConfigurationProvider(source)
    {
        internal static IDictionary<string, string?> Parse(string content)
        {
            var reader = new JsonReader(new() { Stream = Encode(content) });
            reader.Load();
            return reader.Data;
        }
    }
}
