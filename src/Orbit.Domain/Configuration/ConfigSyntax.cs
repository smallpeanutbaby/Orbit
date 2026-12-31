using System.Text.Json;
using System.Xml;
using Orbit.Domain.Common;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace Orbit.Domain.Configuration;

/// <summary>发布前解析结构化配置。错误仅返回位置，不将正文或凭据放入日志、异常响应。</summary>
internal static class ConfigSyntax
{
    // 与 JSON 解析器的默认上限一致。
    private const int MaxDepth = 64;

    /// <summary>只验证语法，不实例化配置中的类型或解析外部资源。文本及 HTML 作为不透明字符串处理。</summary>
    public static void Validate(string format, string content)
    {
        try
        {
            switch (format)
            {
                case "text" or "html": return;
                case "json":
                    using (JsonDocument.Parse(content, new JsonDocumentOptions { AllowDuplicateProperties = false })) { }
                    break;
                case "xml":
                    using (var reader = XmlReader.Create(new StringReader(content),
                               new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null }))
                        while (reader.Read())
                            // 应用逐层递归展开元素，过深的文档会让它栈溢出退出。
                            if (reader.NodeType == XmlNodeType.Element && reader.Depth >= MaxDepth) throw new Fault(ErrorCode.ConfigContentInvalid, "XML 嵌套超过 64 层。");
                    break;
                case "yaml":
                    ReadYaml(content);
                    break;
                case "properties":
                    ReadProperties(content);
                    break;
                default:
                    throw Fault.Invalid("不支持此配置类型。");
            }
        }
        catch (JsonException ex) { throw new Fault(ErrorCode.ConfigContentInvalid, $"JSON 格式错误，行 {(ex.LineNumber ?? 0) + 1}。"); }
        catch (XmlException ex) { throw new Fault(ErrorCode.ConfigContentInvalid, $"XML 格式错误，行 {ex.LineNumber}。"); }
    }

    // 迭代事件流，不展开别名。限制集合深度，并要求别名引用前文的锚点，部分消费者加载这类文档时会崩溃。
    private static void ReadYaml(string content)
    {
        var scanner = new Scanner(new StringReader(content));
        var parser = new Parser(scanner);
        var anchors = new HashSet<AnchorName>();
        var depth = 0;
        try
        {
            while (parser.MoveNext())
            {
                if (parser.Current is MappingStart or SequenceStart) depth++;
                if (parser.Current is MappingEnd or SequenceEnd) depth--;
                if (depth > MaxDepth) throw new Fault(ErrorCode.ConfigContentInvalid, "YAML 嵌套超过 64 层。");
                if (parser.Current is DocumentStart) anchors.Clear();
                if (parser.Current is NodeEvent { Anchor.IsEmpty: false } node) anchors.Add(node.Anchor);
                if (parser.Current is AnchorAlias alias && !anchors.Contains(alias.Value))
                    throw new Fault(ErrorCode.ConfigContentInvalid, $"YAML 引用了未定义的锚点，行 {alias.Start.Line}。");
            }
        }
        // 括号未闭合、标签无效等错误由解析库以通用异常抛出，不带位置，改用扫描器停下的位置。
        catch (Exception ex) when (ex is YamlException or InvalidOperationException or ArgumentException)
        {
            // 正文意外结束时，解析库报告的行号可能比实际行数多一行。
            var lines = content.ReplaceLineEndings("\n").Count(c => c == '\n') + 1;
            var line = Math.Min(ex is YamlException yaml ? yaml.Start.Line : scanner.CurrentPosition.Line, lines);
            throw new Fault(ErrorCode.ConfigContentInvalid, $"YAML 格式错误，行 {line}。");
        }
    }

    // Properties 允许无值键和续行，反斜线只对紧随其后的字符生效。
    private static void ReadProperties(string content)
    {
        using var input = new StringReader(content);
        var number = 0;
        while (input.ReadLine() is { } line)
        {
            number++;
            if (line.TrimStart() is ['#' or '!', ..]) continue;
            for (var i = 0; i < line.Length; i++)
            {
                if (line[i] != '\\' || ++i == line.Length || line[i] != 'u') continue;
                for (var j = 0; j < 4; j++)
                    if (++i == line.Length || !char.IsAsciiHexDigit(line[i]))
                        throw new Fault(ErrorCode.ConfigContentInvalid, $"Properties Unicode 转义错误，行 {number}。");
            }
        }
    }
}
