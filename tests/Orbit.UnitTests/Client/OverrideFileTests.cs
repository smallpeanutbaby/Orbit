using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Threading.Channels;
using Orbit.Client;
using Orbit.Client.Overrides;
using Orbit.Client.Services;
using Orbit.UnitTests.Support;

namespace Orbit.UnitTests.Client;

/// <summary>验证本地应急文件的格式检查、开关切换，以及与读取、订阅和网关跟踪的配合。</summary>
public sealed class OverrideFileTests : IDisposable
{
    private static readonly Uri[] Nodes = [new("http://orbit.local")];
    private readonly string _path = Path.Combine(Path.GetTempPath(), "orbit-" + Guid.NewGuid().ToString("N") + ".json");
    private readonly CancellationTokenSource _stop = new(TimeSpan.FromSeconds(30));

    public void Dispose()
    {
        _stop.Dispose();
        File.Delete(_path);
    }

    private void Write(string text) => File.WriteAllText(_path, text);

    private void Write(bool enabled, params string[] ips) => Write(JsonSerializer.Serialize(new
    {
        enabled,
        services = new[] { new { service = "orders", instances = ips.Select(ip => new { ip, port = 8080 }) } }
    }));

    private static async Task Until(Func<bool> check, string message)
    {
        for (var i = 0; i < 1500 && !check(); i++) await Task.Delay(10);
        Assert.True(check(), message);
    }

    /// <summary>格式错误在启动时就报告，指出位置。开关关闭时也检查，避免故障时才发现文件不能使用。</summary>
    [Theory]
    [InlineData("{", "不是有效的 JSON")]
    [InlineData("[]", "根节点")]
    [InlineData("""{"enabled":"yes"}""", "enabled")]
    [InlineData("""{"services":[{"instances":[]}]}""", "services[0].service")]
    [InlineData("""{"services":[{"service":"a"}]}""", "services[0].instances")]
    [InlineData("""{"services":[{"service":"a","instances":[{"ip":"1.1.1.1","port":1},{"ip":"1.1.1.1"}]}]}""", "services[0].instances[1].port")]
    [InlineData("""{"services":[{"service":"a","instances":[{"ip":"1.1.1.1","port":1,"weight":-1}]}]}""", "weight")]
    [InlineData("""{"services":[{"service":"a","instances":[{"ip":"1.1.1.1","port":1,"metadata":{"v":1}}]}]}""", "metadata")]
    [InlineData("""{"services":[{"service":"a","instances":[]},{"service":" a ","instances":[]}]}""", "重复")]
    [InlineData("""{"configs":[{"key":"a","content":"x: 1"}]}""", "configs[0].format")]
    [InlineData("""{"configs":[{"key":"a","content":{},"format":"yaml"}]}""", "configs[0].format")]
    [InlineData("""{"configs":[{"key":"a","format":"text"}]}""", "configs[0].content")]
    public void RejectsInvalidContent(string text, string reason)
    {
        Write(text);
        Assert.Contains(reason, Assert.Throws<InvalidDataException>(() => new OverrideFile(_path)).Message);
    }

    /// <summary>Orbit 完全不可用时，启动中的应用也能读取和订阅文件中的内容。没有列出的内容仍然访问 Orbit。</summary>
    [Fact]
    public async Task ServesListedItemsWithoutOrbit()
    {
        Write("\uFEFF" + """
            {"enabled":true,
             "services":[{"service":"order-api","instances":[{"ip":"10.0.0.1","port":80,"weight":3,"zone":"hz","metadata":{"v":"1"}},
                                                          {"ip":"10.0.0.2","port":80,"weight":0}]},
                         {"namespaceId":"prod","service":"order-job","instances":[]}],
             "configs":[{"key":"app.json","content":{"b":1,"a":"中文"}},{"key":"app.yaml","format":"yaml","content":"a: 1"}]}
            """);
        var server = new ServiceServer();
        server.Disconnect();
        using var http = new HttpClient(server);
        var client = new OrbitClient(http, Nodes) { Overrides = new(_path) };
        Assert.Equal(new OverrideState(true, 2, 2, null), client.Overrides!.State);

        var item = Assert.Single(await client.Services.DiscoverAsync("order-api"));
        Assert.Equal(("10.0.0.1", 80, 3.0, "hz", "1"), (item.Ip, item.Port, item.Weight, item.Zone, item.Metadata["v"]));
        Assert.Equal(2, (await client.Services.DiscoverAsync("order-api", availableOnly: false)).Count);
        Assert.Empty(await client.Services.DiscoverAsync("order-api", zones: ["sh"]));
        Assert.True((await client.Services.ReadAsync("order-api")).IsLocal);
        Assert.Empty(await client.Services.DiscoverAsync("order-job", "prod"));
        await Assert.ThrowsAsync<HttpRequestException>(() => client.Services.DiscoverAsync("order-job"));

        var config = await client.Configs.GetAsync(new("app.json"));
        Assert.Equal(("json", """{"b":1,"a":"中文"}""", true), (config.Format, config.Content, config.IsLocal));
        Assert.Equal("a: 1", (await client.Configs.ReadAsync(new("app.yaml"))).Value.Content);
        await Assert.ThrowsAsync<HttpRequestException>(() => client.Configs.GetAsync(new("other")));

        await foreach (var change in client.Configs.StreamAsync(new("app.json"), _stop.Token))
        {
            Assert.Equal(config.Revision, change.Revision);
            break;
        }
        await foreach (var list in client.Services.StreamPatternAsync("order-*", ct: _stop.Token))
        {
            Assert.Equal((true, false), (list.IsLocal, list.IsStale));
            Assert.Equal("order-api", Assert.Single(list.Value).Key);
            break;
        }
    }

    /// <summary>网关和调用方跟踪的列表随开关切换。文件写坏或 Orbit 仍未恢复时，保持正在使用的列表。</summary>
    [Fact]
    public async Task TrackingFollowsTheSwitch()
    {
        var server = new ServiceServer();
        server.Publish(("10.0.0.1", 1));
        using var http = new HttpClient(server);
        var states = new ConcurrentQueue<OverrideState>();
        var client = new OrbitClient(http, Nodes) { EmptyProtection = true, Overrides = new(_path) { Changed = states.Enqueue } };
        var (current, updates) = ("", 0);
        var track = new OrbitServiceTarget("orders").TrackAsync(client, list =>
        {
            current = string.Join(",", list.Select(endpoint => endpoint.Address.Address));
            updates++;
        }, ct: _stop.Token);
        await Until(() => current == "10.0.0.1", "没有使用 Orbit 的列表");

        Write(false, "10.9.0.1");
        server.Disconnect();
        await Task.Delay(1500);
        Write(true, "10.9.0.1", "10.9.0.2");
        await Until(() => current == "10.9.0.1,10.9.0.2", "没有改用文件中的列表");
        var count = updates;
        Write("""{"enabled":true,"services":[{"service":"orders" """);
        await Until(() => states.Any(state => state.Error is InvalidDataException), "没有报告文件错误");
        Assert.Equal((count, "10.9.0.1,10.9.0.2"), (updates, current));
        // 运维明确写入的空列表不受推空保护影响。
        Write(true);
        await Until(() => current == "", "没有使用空列表");
        Write(true, "10.9.0.3");
        await Until(() => current == "10.9.0.3", "没有使用新的列表");

        File.Delete(_path);
        await Until(() => states.Last() is { Active: false, Error: null }, "删除文件后没有恢复");
        Assert.Equal("10.9.0.3", current);
        server.Publish(("10.0.0.5", 1));
        server.Reconnect();
        await Until(() => current.Contains("10.0.0.5"), "没有恢复使用 Orbit 的列表");
        Assert.Equal([true, true, true, true, false], states.Select(state => state.Active));
        await _stop.CancelAsync();
        await track;
    }

    /// <summary>按模式订阅时只替换文件中列出的部分。文件的无关变化和 Orbit 推送的其他变化互不影响。</summary>
    [Fact]
    public async Task PatternsReplaceOnlyListedItems()
    {
        var frames = Channel.CreateUnbounded<string>();
        frames.Writer.TryWrite("""
            event: configs
            data: {"namespaceId":"public","group":"DEFAULT_GROUP","items":[{"key":"app-a","revision":1},{"key":"app-b","revision":2}]}


            """);
        using var http = new HttpClient(new OneStream(frames.Reader));
        var client = new OrbitClient(http, Nodes) { Overrides = new(_path) };
        await using var iter = client.Configs.StreamPatternAsync("app-*", ct: _stop.Token).GetAsyncEnumerator();
        async Task<string> Next()
        {
            Assert.True(await iter.MoveNextAsync());
            return string.Join(" ", iter.Current.Select(change => change.Key + "=" + (change.Revision > 1L << 52 ? "local" : change.Revision)));
        }
        Assert.Equal("app-a=1 app-b=2", await Next());
        Write("""{"enabled":true,"configs":[{"key":"app-b","format":"text","content":"b"},{"key":"app-c","format":"text","content":"c"},{"key":"x","format":"text","content":""}]}""");
        Assert.Equal("app-b=local app-c=local", await Next());
        frames.Writer.TryWrite("""
            event: config
            data: {"namespaceId":"public","group":"DEFAULT_GROUP","key":"app-b","revision":7,"deleted":false}

            event: config
            data: {"namespaceId":"public","group":"DEFAULT_GROUP","key":"app-a","revision":8,"deleted":false}


            """);
        Assert.Equal("app-a=8", await Next());
        Write("""{"enabled":false}""");
        Assert.Equal("app-c=0 app-b=7", await Next());
    }

    private sealed class OneStream(ChannelReader<string> frames) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var content = new StreamContent(new FrameStream(frames));
            content.Headers.ContentType = new("text/event-stream");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }
}
