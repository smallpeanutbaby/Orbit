namespace Orbit.Http;

/// <summary>所有错误响应的统一出口。在标准 Problem Details 中附加稳定的 code 字段。</summary>
internal static class ApiProblem
{
    /// <summary>程序按 code 判断原因，detail 只供操作人阅读。</summary>
    internal static Task Write(HttpContext context, int status, string code, string detail) =>
        Results.Problem(detail: detail, statusCode: status,
            extensions: new Dictionary<string, object?> { ["code"] = code }).ExecuteAsync(context);
}
