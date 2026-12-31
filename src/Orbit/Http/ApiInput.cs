using Microsoft.Net.Http.Headers;

namespace Orbit.Http;

/// <summary>统一解析 JSON 命令与查询参数，业务字段由对应的端点模型解释。</summary>
internal static class ApiInput
{
    /// <summary>写操作只接收 JSON 对象。客户端必须发送数字和布尔值本身。</summary>
    internal static async Task<T> Body<T>(this HttpRequest request) where T : class
    {
        if (!request.HasJsonContentType() || !IsUtf8(request.ContentType))
            throw new ApiError(ApiErrorCode.UnsupportedMediaType, "请使用 UTF-8 编码的 application/json 请求体。");
        // 框架不能识别带引号的 "utf-8"。编码已经核对，改为默认写法后再读取。
        request.ContentType = "application/json";
        return await request.ReadFromJsonAsync<T>(request.HttpContext.RequestAborted)
            ?? throw Fault.Invalid("缺少 JSON 请求体。");
    }

    // 框架遇到无法识别的编码时抛出通用异常，会被当作服务端错误。JSON 只使用 UTF-8，其他编码都不接受。
    private static bool IsUtf8(string? contentType) =>
        MediaTypeHeaderValue.TryParse(contentType, out var type) && (!type.Charset.HasValue ||
            HeaderUtilities.RemoveQuotes(type.Charset).Equals("utf-8", StringComparison.OrdinalIgnoreCase));

    /// <summary>查询字段按名称读取。禁止同名字段重复，以免请求含义受参数顺序影响。</summary>
    internal static string? Field(this HttpRequest request, string name)
    {
        if (!request.Query.TryGetValue(name, out var values)) return null;
        return values.Count == 1 ? values[0] : throw Fault.Invalid($"请只提供一个 {name}。");
    }

    /// <summary>标识去除首尾空白。仅允许对省略的字段使用默认值。</summary>
    internal static string Name(string? value, string field, string? fallback = null)
    {
        var text = value?.Trim() ?? fallback;
        if (string.IsNullOrEmpty(text) || text.Length > 200 || text.Any(char.IsControl))
            throw Fault.Invalid($"{field} 长度应为 1 到 200，不能含控制字符。");
        return text;
    }

    internal static string Namespace(string? id) => Name(id, "namespaceId", "public");
    internal static string Group(string? group) => Name(group, "group", "DEFAULT_GROUP");

    /// <summary>先限定页号和页长，再在应用层结果上切片，避免偏移量整数溢出。</summary>
    internal static int PageField(this HttpRequest request, string name, int fallback, int max)
    {
        if (request.Field(name) is not { } raw) return fallback;
        return int.TryParse(raw, out var n) && n >= 1 && n <= max
            ? n : throw Fault.Invalid($"{name} 必须在 1 到 {max} 之间。");
    }
}
