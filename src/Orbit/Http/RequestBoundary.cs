using System.Net;
using System.Text.Json;
using System.Data.Common;

namespace Orbit.Http;

public sealed class ApiError(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}

internal sealed class RequestBoundary(RequestDelegate next, ServerOptions settings, ILogger<RequestBoundary> log)
{
    public async Task InvokeAsync(HttpContext context, IHostApplicationLifetime lifetime)
    {
        var req = context.Request;
        var res = context.Response;
        res.Headers.CacheControl = "no-store";
        res.Headers["X-Content-Type-Options"] = "nosniff";
        res.Headers["Referrer-Policy"] = "no-referrer";
        res.Headers.ContentSecurityPolicy =
            "default-src 'self'; frame-ancestors 'none'; object-src 'none'; base-uri 'none'; form-action 'self'";
        try
        {
            var remote = context.Connection.RemoteIpAddress;
            var host = req.Host.Host.Trim('[', ']');
            if (!settings.AllowRemote && (remote is null || !IPAddress.IsLoopback(remote) ||
                (!host.Equals("localhost", StringComparison.OrdinalIgnoreCase) &&
                 !(IPAddress.TryParse(host, out var address) && IPAddress.IsLoopback(address)))))
                throw new ApiError(403, "仅允许本机访问。");
            if (req.Headers.TryGetValue("Origin", out var origin) &&
                !string.Equals(origin.ToString(), $"{req.Scheme}://{req.Host}", StringComparison.OrdinalIgnoreCase))
                throw new ApiError(403, "不接受跨站请求。");
            if (req.Headers["Sec-Fetch-Site"].ToString() is "cross-site" or "same-site")
                throw new ApiError(403, "请直接打开控制台。");
            await next(context);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested ||
                                                 lifetime.ApplicationStopping.IsCancellationRequested)
        {
            if (!res.HasStarted) res.StatusCode = 499;
        }
        catch (Exception error) when (!res.HasStarted)
        {
            var (status, message) = error switch
            {
                ApiError ex => (ex.Status, ex.Message),
                Fault f => (f.Kind switch
                {
                    Failure.Conflict => 409, Failure.Missing => 404,
                    Failure.TooLarge => 413, _ => 400
                }, f.Message),
                BadHttpRequestException ex => (ex.StatusCode, "请求格式或大小不符合要求。"),
                InvalidDataException => (400, "表单格式或大小不符合要求。"),
                JsonException => (400, "JSON 格式不正确。"),
                DbException => (503, "数据存储暂不可用，请稍后重试。"),
                _ => (500, "内部错误，请检查服务端日志。")
            };
            if (status >= 500)
                log.LogError("请求 {RequestId} {Path} 失败，类型 {Type}，位置 {Stack}",
                    context.TraceIdentifier, req.Path, error.GetType().Name, error.StackTrace);
            res.StatusCode = status;
            res.ContentType = "text/plain; charset=utf-8";
            await res.WriteAsync(message);
        }
    }
}
