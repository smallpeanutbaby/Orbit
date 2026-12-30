using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orbit.Extensions;
using Orbit.UnitTests.Support;

namespace Orbit.UnitTests.Extensions;

/// <summary>验证会让应用选项失效的发布不会生效，运行中的应用继续使用原值。</summary>
public sealed class OptionsCheckTests
{
    private readonly ConfigServer _server = new();
    private readonly LogRecorder _log = new();

    private async Task<IHost> StartAsync(Action<HostApplicationBuilder> configure, bool optional = false,
        Dictionary<string, string?>? local = null)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new());
        builder.Configuration.AddInMemoryCollection(local ?? []);
        builder.Logging.AddProvider(_log);
        builder.AddOrbit(options =>
        {
            options.Endpoints.Add(new("http://orbit.local"));
            options.Handler = _server;
        }).AddConfig("orders", optional);
        configure(builder);
        var host = builder.Build();
        await host.StartAsync();
        await Until(() => _server.Reads >= 2);
        return host;
    }

    private static async Task Until(Func<bool> check)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (!check()) await Task.Delay(10, limit.Token);
    }

    private bool Logged(string text) => _log.Lines.Any(line => line.Contains(text));

    /// <summary>类型错误和超出范围都不生效。三种读取方式保持一致，日志指出选项和键，不包含正文。</summary>
    [Theory]
    [InlineData("""{"Size":"secret-7","Note":"secret-7"}""")]
    [InlineData("""{"Size":777,"Note":"secret-7"}""")]
    public async Task KeepsWorkingOptions(string bad)
    {
        _server.Set("json", """{"Size":1}""", 5);
        using var host = await StartAsync(builder => builder.Services.AddOptions<LimitOptions>()
            .BindConfiguration("").Validate(limit => limit.Size <= limit.Max, "超出上限"));
        var monitor = host.Services.GetRequiredService<IOptionsMonitor<LimitOptions>>();
        var configuration = host.Services.GetRequiredService<IConfiguration>();
        Assert.Equal(1, monitor.CurrentValue.Size);

        _server.Publish("json", bad, 6);
        await Until(() => Logged("忽略配置"));
        using (var scope = host.Services.CreateScope())
            Assert.Equal(1, scope.ServiceProvider.GetRequiredService<IOptionsSnapshot<LimitOptions>>().Value.Size);
        Assert.Equal(1, monitor.CurrentValue.Size);
        Assert.Equal("1", configuration["Size"]);
        Assert.Null(configuration["Note"]);
        Assert.True(Logged("LimitOptions") && Logged("Note、Size"));
        Assert.DoesNotContain(_log.Lines, line => line.Contains("secret-7") || line.Contains("777"));

        _server.Publish("json", """{"Size":2}""", 7);
        await Until(() => monitor.CurrentValue.Size == 2);
        await host.StopAsync();
    }

    /// <summary>命名选项同样受保护。启动时就无效的选项与发布无关，不能阻止其他配置更新。</summary>
    [Fact]
    public async Task IgnoresOptionsThatWereAlreadyBroken()
    {
        _server.Set("json", """{"Size":1}""", 5);
        using var host = await StartAsync(builder =>
        {
            builder.Services.Configure<LimitOptions>("paged", builder.Configuration);
            builder.Services.Configure<LimitOptions>("legacy", builder.Configuration.GetSection("Legacy"));
        }, local: new() { ["Legacy:Size"] = "none" });
        var monitor = host.Services.GetRequiredService<IOptionsMonitor<LimitOptions>>();
        _server.Publish("json", """{"Size":2}""", 6);
        await Until(() => monitor.Get("paged").Size == 2);
        _server.Publish("json", """{"Size":"x"}""", 7);
        await Until(() => Logged("LimitOptions(paged)"));
        Assert.Equal(2, monitor.Get("paged").Size);
        Assert.DoesNotContain(_log.Lines, line => line.Contains("忽略配置") && line.Contains("legacy"));
        await host.StopAsync();
    }

    /// <summary>选项依赖两项配置时，先到的一项校验失败，等另一项生效后自动重试，不需要重新发布。</summary>
    [Fact]
    public async Task RetriesAfterRelatedConfigArrives()
    {
        var limits = new ConfigServer("limits");
        _server.Set("json", """{"Size":1}""", 5);
        limits.Set("json", """{"Max":5}""", 6);
        var builder = Host.CreateEmptyApplicationBuilder(new());
        builder.Logging.AddProvider(_log);
        builder.AddOrbit(options =>
        {
            options.Endpoints.Add(new("http://orbit.local"));
            options.Handler = new Router(_server, limits);
        }).AddConfig("orders").AddConfig("limits");
        builder.Services.AddOptions<LimitOptions>().BindConfiguration("").Validate(limit => limit.Size <= limit.Max, "超出上限");
        using var host = builder.Build();
        await host.StartAsync();
        await Until(() => _server.Reads == 2 && limits.Reads == 2);
        var monitor = host.Services.GetRequiredService<IOptionsMonitor<LimitOptions>>();

        _server.Publish("json", """{"Size":50}""", 7);
        await Until(() => Logged("忽略配置"));
        Assert.Equal((1, 5), (monitor.CurrentValue.Size, monitor.CurrentValue.Max));
        limits.Publish("json", """{"Max":60}""", 8);
        await Until(() => monitor.CurrentValue.Size == 50);
        Assert.Equal(60, monitor.CurrentValue.Max);
        // 没有被拒绝的配置时，其他配置变化不会引起额外读取。
        var reads = _server.Reads;
        limits.Publish("json", """{"Max":70}""", 9);
        await Until(() => monitor.CurrentValue.Max == 70);
        await Task.Delay(100);
        Assert.Equal(reads, _server.Reads);
        await host.StopAsync();
    }

    // 按请求中的配置键分发到两个独立的配置服务。
    private sealed class Router(ConfigServer orders, ConfigServer limits) : HttpMessageHandler
    {
        private readonly HttpMessageInvoker _orders = new(orders), _limits = new(limits);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            (request.RequestUri!.Query.Contains("key=limits") ? _limits : _orders).SendAsync(request, ct);
    }

    /// <summary>删除可选配置后，本地值无法使用时继续保留 Orbit 中的最后一份值。</summary>
    [Fact]
    public async Task ChecksDeletionOfOptionalConfig()
    {
        _server.Set("json", """{"Size":1}""", 5);
        using var host = await StartAsync(builder => builder.Services.AddOptions<LimitOptions>().BindConfiguration(""),
            optional: true, local: new() { ["Size"] = "local" });
        var monitor = host.Services.GetRequiredService<IOptionsMonitor<LimitOptions>>();
        _server.Delete();
        await Until(() => Logged("已删除，保留当前值"));
        Assert.Equal(1, monitor.CurrentValue.Size);
        _server.Publish("json", """{"Size":3}""", 8);
        await Until(() => monitor.CurrentValue.Size == 3);
        await host.StopAsync();
    }
}
