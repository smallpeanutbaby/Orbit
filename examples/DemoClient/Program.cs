using System.Net.Http.Json;
using System.Text.Json;

// dotnet run --project examples/DemoClient [-- --watch]
using var http = new HttpClient
{
    BaseAddress = new Uri(Environment.GetEnvironmentVariable("ORBIT_URL") ?? "http://127.0.0.1:8848"),
    Timeout = TimeSpan.FromSeconds(5)
};
using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
var watch = args.Contains("--watch");
var ns = "demo-" + Guid.NewGuid().ToString("N")[..12];
Console.WriteLine($"服务器 {http.BaseAddress}   控制台命名空间 {ns}");

// 仅演示注册协议，示例地址上没有启动业务服务器。
const string instance = "/nacos/v1/ns/instance";
const string configs = "/nacos/v1/cs/configs";
var host = new Dictionary<string, string>
{
    ["namespaceId"] = ns, ["serviceName"] = "demo-orders",
    ["ip"] = "127.0.0.1", ["port"] = "18080", ["ephemeral"] = "true"
};
var key = new Dictionary<string, string>
{
    ["tenant"] = ns, ["group"] = "DEFAULT_GROUP", ["dataId"] = "orders.json"
};
var registered = false;
var published = false;
try
{
    await SendAsync(HttpMethod.Post, instance, host);
    registered = true;
    Console.WriteLine("已注册临时实例 demo-orders · 127.0.0.1:18080");

    // 配置接口用 tenant 表示命名空间。只允许新建，避免覆盖已有内容。
    await SendAsync(HttpMethod.Post, configs, new(key)
    {
        ["type"] = "json", ["content"] = """{"pageSize":20}""", ["expectedRevision"] = "0"
    });
    published = true;
    var content = await http.GetStringAsync($"{configs}?{await QueryAsync(key)}");
    Console.WriteLine($"已读取 orders.json · {content}");
    if (watch) Console.WriteLine("正在持续发送心跳，按 Ctrl+C 注销并退出。");

    do
    {
        var reply = await SendAsync(HttpMethod.Put, $"{instance}/beat", host);
        using var beat = JsonDocument.Parse(reply);
        if (beat.RootElement.GetProperty("code").GetInt32() != 10200)
            throw new HttpRequestException($"心跳失败，服务端返回 {reply}");

        var list = await http.GetFromJsonAsync<JsonElement>(
            $"{instance}/list?namespaceId={ns}&serviceName=demo-orders&healthyOnly=true");
        var hosts = list.GetProperty("hosts");
        Console.WriteLine($"{DateTime.Now:HH:mm:ss} 心跳成功，发现 {hosts.GetArrayLength()} 个健康实例。");
        if (!watch) break;
        var delay = beat.RootElement.GetProperty("clientBeatInterval").GetInt32();
        await Task.Delay(delay, stop.Token);
    } while (!stop.IsCancellationRequested);
}
catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
catch (Exception ex)
{
    Console.Error.WriteLine($"演示失败，请检查服务端地址和运行状态。{ex.Message}");
    Environment.ExitCode = 1;
}
finally
{
    if (registered) await CleanupAsync(instance, host, "已注销临时实例");
    if (published) await CleanupAsync(configs, key, "已删除演示配置");
}

async Task<string> SendAsync(HttpMethod method, string url, Dictionary<string, string> fields)
{
    using var request = new HttpRequestMessage(method, url) { Content = new FormUrlEncodedContent(fields) };
    using var response = await http.SendAsync(request);
    response.EnsureSuccessStatusCode();
    return await response.Content.ReadAsStringAsync();
}

static async Task<string> QueryAsync(Dictionary<string, string> fields)
{
    using var form = new FormUrlEncodedContent(fields);
    return await form.ReadAsStringAsync();
}

async Task CleanupAsync(string path, Dictionary<string, string> fields, string message)
{
    try
    {
        using var response = await http.DeleteAsync($"{path}?{await QueryAsync(fields)}");
        response.EnsureSuccessStatusCode();
        Console.WriteLine(message);
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"清理失败，请检查命名空间 {ns} 中的 {path}。{ex.Message}");
        Environment.ExitCode = 1;
    }
}
