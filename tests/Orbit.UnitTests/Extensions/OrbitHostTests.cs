using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orbit.Client;
using Orbit.Client.Services;
using Orbit.Extensions;
using Orbit.UnitTests.Support;

namespace Orbit.UnitTests.Extensions;

/// <summary>使用通用宿主验证连接设置、日志接入、资源释放和注册参数。</summary>
public sealed class OrbitHostTests
{
    private readonly ConfigServer _server = new();

    private HostApplicationBuilder Create(params (string Key, string Value)[] settings)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new());
        builder.Configuration.AddInMemoryCollection(settings.ToDictionary(item => item.Key, item => (string?)item.Value));
        return builder;
    }

    /// <summary>连接设置来自配置节，代码可以覆盖。容器中取得的是同一个客户端。</summary>
    [Fact]
    public async Task BindsSettingsAndSharesOneClient()
    {
        _server.Set("json", """{"Size":1}""", 5);
        var builder = Create(("OrbitClient:Endpoints:0", "http://orbit.local"), ("OrbitClient:Username", "orders-api"),
            ("OrbitClient:Password", "from-config"),
            ("OrbitClient:ClientId", "web-1"), ("OrbitClient:NamespaceId", "public"), ("OrbitClient:Timeout", "00:00:03"));
        builder.AddOrbit(options =>
        {
            Assert.Equal(TimeSpan.FromSeconds(3), options.Timeout);
            options.Password = "from-code";
            options.Handler = _server;
        }).AddConfig("orders", section: "Orders");
        Assert.Equal("1", builder.Configuration["Orders:Size"]);
        using var host = builder.Build();
        await host.StartAsync();
        var client = host.Services.GetRequiredService<OrbitClient>();
        Assert.Same(client, host.Services.GetRequiredService<OrbitClient>());
        Assert.Equal(5, (await client.Configs.GetAsync(new("orders"))).Revision);
        await host.StopAsync();
        Assert.All(_server.Calls, call => Assert.Equal("Basic b3JkZXJzLWFwaTpmcm9tLWNvZGU=", call.Auth));
        Assert.Contains(_server.Calls, call => call.Uri.Query.Contains("clientId=web-1"));
    }

    /// <summary>容器建成前产生的降级提示，在日志系统就绪后补写。</summary>
    [Fact]
    public async Task ReportsStartupProblemsOnceLoggingIsReady()
    {
        _server.Offline = true;
        var log = new LogRecorder();
        var builder = Create(("OrbitClient:Endpoints:0", "http://orbit.local"));
        builder.Logging.AddProvider(log);
        builder.AddOrbit(options => options.Handler = _server).AddConfig("orders", optional: true);
        Assert.Empty(log.Lines);
        using var host = builder.Build();
        await host.StartAsync();
        Assert.Contains(log.Lines, line => line.Contains("暂时无法读取可选配置"));
        await host.StopAsync();
    }

    /// <summary>设置本地应急文件后，打开开关时配置立即改变，关闭后恢复，并留下日志。</summary>
    [Fact]
    public async Task OverrideFileReplacesConfiguration()
    {
        var path = Path.Combine(Path.GetTempPath(), "orbit-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            _server.Set("json", """{"Size":1}""", 5);
            var log = new LogRecorder();
            var builder = Create(("OrbitClient:Endpoints:0", "http://orbit.local"), ("OrbitClient:OverrideFile", path));
            builder.Logging.AddProvider(log);
            builder.AddOrbit(options => options.Handler = _server).AddConfig("orders");
            using var host = builder.Build();
            await host.StartAsync();
            Assert.Equal("1", builder.Configuration["Size"]);
            File.WriteAllText(path, """{"enabled":true,"configs":[{"key":"orders","content":{"Size":9}}]}""");
            await Until("9");
            File.Delete(path);
            await Until("1");
            await host.StopAsync();
            Assert.Contains(log.Lines, line => line.StartsWith("Warning 正在使用本地应急文件") && line.Contains("0 个服务和 1 个配置"));
            Assert.Contains(log.Lines, line => line.Contains("改用本地应急文件中的内容"));
            Assert.Contains(log.Lines, line => line.Contains("本地应急文件已经关闭"));

            async Task Until(string size)
            {
                for (var i = 0; i < 1000 && builder.Configuration["Size"] != size; i++) await Task.Delay(10);
                Assert.Equal(size, builder.Configuration["Size"]);
            }
        }
        finally { File.Delete(path); }
    }

    /// <summary>缺少地址、重复接入和无效的注册参数在构建阶段报告。</summary>
    [Fact]
    public void RejectsInvalidSetup()
    {
        Assert.Contains("OrbitClient:Endpoints", Assert.Throws<InvalidOperationException>(() => Create().AddOrbit()).Message);

        var builder = Create(("OrbitClient:Endpoints:0", "http://orbit.local"));
        var orbit = builder.AddOrbit(options => options.Handler = _server);
        Assert.Throws<InvalidOperationException>(() => builder.AddOrbit());
        Assert.Throws<ArgumentException>(() => orbit.AddRegistration(" ", 8080));
        Assert.Throws<ArgumentOutOfRangeException>(() => orbit.AddRegistration("orders", 0));
        Assert.Throws<ArgumentException>(() => orbit.AddRegistration("orders", 8080, ip: "orders.local"));
        Assert.Throws<ArgumentException>(() => orbit.AddRegistration("orders", 8080,
            settings: new InstanceSettings(Ephemeral: false)));
    }

    /// <summary>注册被拒绝时应用仍能启动和退出，日志给出状态码。同一进程可注册多个服务，省略 IP 时使用出站地址。</summary>
    [Fact]
    public async Task KeepsRunningWhenRegistrationIsDenied()
    {
        _server.Status = HttpStatusCode.Forbidden;
        var log = new LogRecorder();
        var builder = Create(("OrbitClient:Endpoints:0", "http://127.0.0.1:8848"));
        builder.Logging.AddProvider(log);
        builder.AddOrbit(options => options.Handler = _server)
            .AddRegistration("orders", 8080).AddRegistration("orders-grpc", 8081);
        using var host = builder.Build();
        await host.StartAsync();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (log.Lines.Count(line => line.Contains("403")) < 2) await Task.Delay(10, limit.Token);
        Assert.Contains(log.Lines, line => line.Contains("orders-grpc"));
        await host.StopAsync(limit.Token);
        Assert.All(_server.Calls, call => Assert.Contains("\"ip\":\"127.0.0.1\"", call.Body));
    }
}
