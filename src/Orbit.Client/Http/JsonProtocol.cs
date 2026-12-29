using System.Text.Json;
using System.Text.Json.Serialization;

namespace Orbit.Client.Http;

/// <summary>统一 JSON 字段命名、必填字段检查与错误详情读取。</summary>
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
    internal static string? ErrorDetail(byte[] bytes)
    {
        if (bytes.Length == 0) return null;
        try
        {
            using var document = JsonDocument.Parse(bytes);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("detail", out var detail) &&
                detail.ValueKind == JsonValueKind.String ? detail.GetString() : null;
        }
        catch (JsonException) { return null; }
    }
}
