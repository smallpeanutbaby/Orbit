using System.Data.Common;
using System.Diagnostics;
using Orbit.Application.Operations;
using System.Net;
using System.Text.Json;

namespace Orbit.Http;

/// <summary>在路由、登录和静态资源之前统一设置响应头、执行来源检查并映射错误。</summary>
internal sealed class RequestBoundary(RequestDelegate next, ServerOptions settings, ILogger<RequestBoundary> log, RuntimeMetrics metrics)
{
    // 按 URI 规则比较协议、主机和端口。部分代理会在 Host 中附带默认端口，仍属于同一来源。
    private static void CheckOrigin(string value, HttpRequest req)
    {
        if (Uri.TryCreate(value, UriKind.Absolute, out var origin) &&
            Uri.TryCreate($"{req.Scheme}://{req.Host}", UriKind.Absolute, out var target))
        {
            if (Uri.Compare(origin, target, UriComponents.SchemeAndServer, UriFormat.UriEscaped,
                    StringComparison.OrdinalIgnoreCase) == 0) return;
            // 主机相同而只有协议降级，通常是 HTTPS 代理尚未登记。仍然拒绝，但指出需要修改的设置。
            if (origin.Scheme == Uri.UriSchemeHttps && target.Scheme == Uri.UriSchemeHttp &&
                origin.IdnHost.Equals(target.IdnHost, StringComparison.OrdinalIgnoreCase))
                throw new ApiError(ApiErrorCode.ProxyNotTrusted, "浏览器使用 HTTPS，但服务端收到的是 HTTP。请在服务端设置 Orbit__TrustedProxies，并让代理传递 X-Forwarded-Proto。");
        }
        throw new ApiError(ApiErrorCode.CrossSiteRequest, "不接受跨站请求。");
    }

    /// <summary>按实际请求来源判断本机与同源约束。未发送响应头时才可改写错误结果。</summary>
    public async Task InvokeAsync(HttpContext context, IHostApplicationLifetime lifetime)
    {
        var req = context.Request;
        var res = context.Response;
        var started = Stopwatch.GetTimestamp();
        var trace = Activity.Current?.TraceId.ToString() ?? context.TraceIdentifier;
        res.Headers["X-Trace-Id"] = trace;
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
                throw new ApiError(ApiErrorCode.LocalAccessOnly, "仅允许本机访问。");
            if (req.Headers.TryGetValue("Origin", out var origin)) CheckOrigin(origin.ToString(), req);
            if (req.Headers["Sec-Fetch-Site"].ToString() is "cross-site" or "same-site")
                throw new ApiError(ApiErrorCode.CrossSiteRequest, "请直接打开控制台。");
            await next(context);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested ||
                                                 lifetime.ApplicationStopping.IsCancellationRequested)
        {
            if (!res.HasStarted) res.StatusCode = 499;
        }
        catch (Exception error) when (!res.HasStarted)
        {
            // 区分业务冲突、输入错误和存储暂时不可用，客户端据此决定是否重新读取或稍后重试。
            var (status, code, message) = error switch
            {
                ApiError ex => (ex.Code.Status, ex.Code.Name, ex.Message),
                Fault f => (f.Kind switch
                {
                    Failure.Conflict => 409, Failure.Missing => 404,
                    Failure.TooLarge => 413, Failure.Unavailable => 503, _ => 400
                }, f.Code.Name, f.Message),
                BadHttpRequestException ex => (ex.StatusCode, ApiErrorCode.ForStatus(ex.StatusCode), "请求格式或大小不符合要求。"),
                JsonException => (400, ErrorCode.InvalidRequest.Name, "JSON 格式不正确。"),
                DbException or EndOfStreamException or TimeoutException or StorageUnavailableException => (503, ErrorCode.StorageUnavailable.Name, "数据存储暂不可用，请稍后重试。"),
                _ => (500, ApiErrorCode.InternalError.Name, "内部错误，请检查服务端日志。")
            };
            // 节点主动拒绝新连接不是故障，迁移期间可能有大量客户端重连。
            if (status >= 500 && code != ApiErrorCode.NodeNotReady.Name)
                log.LogError("请求 {RequestId} {Path} 失败，类型 {Type}，位置 {Stack}",
                    trace, req.Path, error.GetType().Name, error.StackTrace);
            await ApiProblem.Write(context, status, code, message);
        }
        finally
        {
            metrics.Count("requests");
            if (res.StatusCode == 409) metrics.Count("conflicts");
            if (res.StatusCode >= 500) metrics.Count("server_errors");
            if (context.GetEndpoint() is RouteEndpoint route)
            {
                var template = route.RoutePattern.RawText;
                if (template == "/api/v1/configs/watch") metrics.Watch.Record(started);
                log.LogDebug("Trace {TraceId} {Method} {Route} {Status} {DurationMs} ms · 账号 {Account} · 来源 {Source}",
                    trace, req.Method, template, res.StatusCode, Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                    (context.Items[typeof(UserScope)] as UserScope?)?.Actor ?? "-", context.Connection.RemoteIpAddress);
            }
        }
    }
}
