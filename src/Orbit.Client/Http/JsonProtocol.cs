using System.Text.Json;
using System.Text.Json.Serialization;

namespace Orbit.Client.Http;

/// <summary>统一 JSON 字段命名、必填字段检查与错误响应读取。</summary>
internal static class JsonProtocol
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        // 未赋值的可选字段必须省略，显式传入 false、0 或空字典仍有业务意义。
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        NumberHandling = JsonNumberHandling.Strict
    };

    internal static byte[] Encode(object value) => JsonSerializer.SerializeToUtf8Bytes(value, Options);

    internal static T Decode<T>(byte[] bytes) =>
        JsonSerializer.Deserialize<T>(bytes, Options) ?? throw new JsonException("服务端返回了空对象。");

    // 代理可能返回纯文本或 HTML。解析失败时仍应保留原始状态码，供重试策略判断。
    internal static (string? Code, string? Detail) DecodeError(byte[] bytes)
    {
        if (bytes.Length == 0) return default;
        try
        {
            using var document = JsonDocument.Parse(bytes);
            var problem = document.RootElement;
            if (problem.ValueKind != JsonValueKind.Object) return default;
            var code = Text(problem, "code");
            // 错误码会写入异常消息和日志，只接受约定的格式，不带出其他系统返回的任意内容。
            var valid = code is { Length: > 0 and <= 64 } && code.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '_');
            return (valid ? code : null, Text(problem, "detail"));
        }
        catch (JsonException) { return default; }
    }

    private static string? Text(JsonElement problem, string name) =>
        problem.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
