using DemoClient;
using Orbit.Client;

// dotnet run --project examples/DemoClient [-- --watch]
// 整个示例复用连接池。四秒是单个节点的超时时间，关闭自动重定向以限制目标地址。
using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
{
    Timeout = TimeSpan.FromSeconds(4)
};
// 地址按优先顺序填写，只能来自同一服务端集群。账号和密码由运行环境提供。
var endpoints = (Environment.GetEnvironmentVariable("ORBIT_URL") ?? "http://127.0.0.1:8848")
    .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
    .Select(value => new Uri(value)).ToArray();
var client = new OrbitClient(http, endpoints,
    Environment.GetEnvironmentVariable("ORBIT_USERNAME"), Environment.GetEnvironmentVariable("ORBIT_PASSWORD"),
    expectedClusterId: Environment.GetEnvironmentVariable("ORBIT_CLUSTER_ID"), appId: "demo-orders");
// Ctrl+C 中止等待，已发出的请求按自身超时收尾，再进入 finally 清理。
using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
var watch = args.Contains("--watch");
// 每次运行使用独立命名空间，避免并行演示相互覆盖或删除彼此的数据。
var ns = "demo-" + Guid.NewGuid().ToString("N")[..12];
Console.WriteLine($"服务端节点数 {endpoints.Length}   控制台命名空间 {ns}");

var registration = new DemoRegistration(client, ns);
var configuration = new DemoConfiguration(client, ns);
try
{
    if (args.Contains("--managed"))
    {
        await registration.RunManagedAsync(stop.Token);
        return;
    }

    await registration.RegisterAsync();
    await configuration.PublishAsync();
    if (watch) Console.WriteLine("正在持续发送心跳，按 Ctrl+C 注销并退出。");

    do
    {
        var delay = await registration.BeatAndDiscoverAsync();
        if (!watch) break;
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
    await CleanupAsync("演示实例", registration.UnregisterAsync);
    await CleanupAsync("演示配置", configuration.DeleteIfUnchangedAsync);
}

// 两项清理独立处理，即使注销失败也继续尝试删除配置，并以非零退出码报告失败。
async Task CleanupAsync(string item, Func<Task> cleanup)
{
    try
    {
        await cleanup();
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"清理失败，请检查命名空间 {ns} 中的{item}。{ex.Message}");
        Environment.ExitCode = 1;
    }
}
