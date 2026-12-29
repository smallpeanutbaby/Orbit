using System.Net;
using System.Text.Json;
using Orbit;

var builder = WebApplication.CreateBuilder(args);
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
builder.WebHost.ConfigureKestrel(server =>
{
    server.AddServerHeader = false;
    server.Limits.MaxRequestBodySize = 1024 * 1024;
});

// 单机开发版没有账户系统，只接受来自本机的请求。
var urls = builder.Configuration["urls"] ?? "http://127.0.0.1:8848";
foreach (var url in urls.Split(';', StringSplitOptions.RemoveEmptyEntries))
    if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !uri.IsLoopback ||
        uri.Scheme != Uri.UriSchemeHttp)
        throw new InvalidOperationException("请将 Orbit 绑定到本机 HTTP 地址，如 http://127.0.0.1:8848。");
builder.WebHost.UseUrls(urls.Split(';', StringSplitOptions.RemoveEmptyEntries));

var options = builder.Configuration.GetSection("Orbit");
var settings = new Settings(
    Path.GetFullPath(options["DataDirectory"] ?? "data", builder.Environment.ContentRootPath),
    options.GetValue("UnhealthyAfterMs", 15000), options.GetValue("ExpireAfterMs", 30000));
if (settings.UnhealthyAfterMs < 300 || settings.ExpireAfterMs <= settings.UnhealthyAfterMs)
    throw new InvalidOperationException("健康超时至少为 300 毫秒，移除超时必须大于健康超时。");

builder.Services.AddSingleton(settings);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<Storage>();
builder.Services.AddSingleton<Registry>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Registry>());
builder.Services.AddSingleton<ConfigCenter>();

var app = builder.Build();
var registry = app.Services.GetRequiredService<Registry>();
var center = app.Services.GetRequiredService<ConfigCenter>();
var store = app.Services.GetRequiredService<Storage>();

app.Use(async (context, next) =>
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
        if (remote is null || !IPAddress.IsLoopback(remote) ||
            (!host.Equals("localhost", StringComparison.OrdinalIgnoreCase) &&
             !(IPAddress.TryParse(host, out var address) && IPAddress.IsLoopback(address))))
            throw new ApiError(403, "Orbit 只允许本机访问。");
        if (req.Headers.TryGetValue("Origin", out var origin) &&
            !string.Equals(origin.ToString(), $"{req.Scheme}://{req.Host}", StringComparison.OrdinalIgnoreCase))
            throw new ApiError(403, "不接受跨站请求。");
        if (req.Headers["Sec-Fetch-Site"].ToString() is "cross-site" or "same-site")
            throw new ApiError(403, "请从本机直接打开控制台。");
        await next();
    }
    catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested ||
                                             app.Lifetime.ApplicationStopping.IsCancellationRequested)
    {
        if (!res.HasStarted) res.StatusCode = 499;
    }
    catch (Exception e) when (!res.HasStarted)
    {
        var (status, message) = e switch
        {
            ApiError ex => (ex.Status, ex.Message),
            BadHttpRequestException ex => (ex.StatusCode, "请求格式或大小不符合要求。"),
            InvalidDataException => (400, "表单格式或大小不符合要求。"),
            JsonException => (400, "JSON 格式不正确。"),
            _ => (500, "内部错误，请检查服务端日志。")
        };
        if (status == 500) app.Logger.LogError(e, "处理 {Path} 时发生错误", req.Path);
        res.StatusCode = status;
        res.ContentType = "text/plain; charset=utf-8";
        await res.WriteAsync(message);
    }
});

app.UseDefaultFiles();
app.UseStaticFiles();
app.MapGet("/health", () => Results.Json(new { status = "UP", application = "Orbit" }));
app.MapNaming(registry, settings);
app.MapConfig(center);
app.MapConsole(registry, center, store);
app.Lifetime.ApplicationStarted.Register(() =>
    app.Logger.LogInformation("Orbit 已启动，控制台 {Urls}，数据目录 {Directory}",
        string.Join(", ", app.Urls), settings.DataDirectory));
app.Run();
