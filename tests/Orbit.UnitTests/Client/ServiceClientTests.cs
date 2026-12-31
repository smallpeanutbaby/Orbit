using System.Net;
using System.Text.Json;
using Orbit.Client;
using Orbit.Client.Services;
using Orbit.UnitTests.Support;

namespace Orbit.UnitTests.Client;

/// <summary>检查实例管理的 JSON 字段、续约重试策略和服务发现范围。</summary>
public sealed class ServiceClientTests
{
    private static readonly Uri[] Nodes = [new("https://a.local"), new("https://b.local")];
    private static readonly InstanceKey Key = new("orders", "127.0.0.1", 8080, "team", "shop", "east");
    private const string Instance = """
        {"namespaceId":"team","group":"shop","service":"orders","zone":"east","ip":"127.0.0.1",
         "port":8080,"weight":1.5,"enabled":true,"healthy":true,"ephemeral":true,"metadata":{"release":"blue"},
         "lastBeat":1234,"stateTag":"state-1"}
        """;

    /// <summary>注册发送数字、布尔和元数据对象。注销显式携带状态标记，防止清理时误删已修改实例。</summary>
    [Fact]
    public async Task RegistersAndConditionallyRemovesAnInstance()
    {
        var handler = new RecordingHandler(i => i == 1 ? HttpStatusCode.Created : HttpStatusCode.NoContent)
        {
            JsonBody = _ => Instance
        };
        using var http = new HttpClient(handler);
        var services = new OrbitClient(http, Nodes).Services;
        var settings = new InstanceSettings(Weight: 1.5, Ephemeral: true,
            Metadata: new Dictionary<string, string> { ["release"] = "blue" });
        var host = await services.RegisterAsync(Key, settings);
        await services.UnregisterAsync(Key, host.StateTag);

        var create = handler.Calls[0];
        Assert.Equal(HttpMethod.Post, create.Method);
        Assert.Equal("/api/v1/instances", create.Uri.AbsolutePath);
        Assert.Equal("application/json", create.MediaType);
        using var json = JsonDocument.Parse(create.Body!);
        var root = json.RootElement;
        Assert.Equal(8080, root.GetProperty("port").GetInt32());
        Assert.True(root.GetProperty("ephemeral").GetBoolean());
        Assert.Equal(1.5, root.GetProperty("weight").GetDouble());
        Assert.Equal("blue", root.GetProperty("metadata").GetProperty("release").GetString());
        var delete = handler.Calls[1];
        Assert.Equal(HttpMethod.Delete, delete.Method);
        Assert.Null(delete.Body);
        Assert.Contains("expectedState=state-1", delete.Uri.Query);
    }

    /// <summary>编辑只提交明确赋值的字段。零与 false 必须传输，未选择的字段保持省略。</summary>
    [Fact]
    public async Task PatchKeepsExplicitFalseAndZero()
    {
        var handler = new RecordingHandler(_ => HttpStatusCode.OK) { JsonBody = _ => Instance };
        using var http = new HttpClient(handler);
        var services = new OrbitClient(http, Nodes).Services;
        var original = await services.GetAsync(Key);
        await services.UpdateAsync(Key, new(Weight: 0, Enabled: false), original.StateTag);

        var edit = handler.Calls[1];
        Assert.Equal(HttpMethod.Patch, edit.Method);
        using var json = JsonDocument.Parse(edit.Body!);
        var body = json.RootElement;
        Assert.False(body.GetProperty("enabled").GetBoolean());
        Assert.Equal(0d, body.GetProperty("weight").GetDouble());
        Assert.Equal("state-1", body.GetProperty("expectedState").GetString());
        Assert.False(body.TryGetProperty("healthy", out _));
        Assert.False(body.TryGetProperty("metadata", out _));
    }

    /// <summary>超时和连接失败后，新节点收到同一份心跳，后续请求优先使用成功的节点。</summary>
    [Fact]
    public async Task HeartbeatReplaysTheSameJsonOnlyOnRetryableErrors()
    {
        var handler = new RecordingHandler(i => i switch
        {
            1 => throw new TaskCanceledException("timeout"),
            2 => throw new HttpRequestException(HttpRequestError.ConnectionError),
            _ => HttpStatusCode.OK
        })
        {
            JsonBody = _ => """{"intervalMs":1200}"""
        };
        using var http = new HttpClient(handler);
        var client = new OrbitClient(http, [.. Nodes, new("https://c.local")]);
        Assert.Equal(1200, await client.Services.HeartbeatAsync(Key));
        await client.Services.HeartbeatAsync(Key);

        Assert.Equal(new[] { "a.local", "b.local", "c.local", "c.local" }, handler.Calls.Select(c => c.Uri.Host));
        Assert.All(handler.Calls, call =>
        {
            Assert.Equal(HttpMethod.Post, call.Method);
            Assert.Equal("/api/v1/instances/heartbeat", call.Uri.AbsolutePath);
            Assert.Equal(handler.Calls[0].Body, call.Body);
        });
        using var json = JsonDocument.Parse(handler.Calls[0].Body!);
        Assert.Equal("orders", json.RootElement.GetProperty("service").GetString());
        Assert.Equal("east", json.RootElement.GetProperty("zone").GetString());
    }

    /// <summary>原实例已过期时返回缺失状态，由调用方判断是否重新注册。</summary>
    [Fact]
    public async Task MissingHeartbeatDoesNotTriggerAutomaticRegistration()
    {
        var handler = new RecordingHandler(_ => HttpStatusCode.NotFound);
        using var http = new HttpClient(handler);
        var services = new OrbitClient(http, Nodes).Services;
        var error = await Assert.ThrowsAsync<OrbitException>(() => services.HeartbeatAsync(Key));
        Assert.Equal(HttpStatusCode.NotFound, error.StatusCode);
        Assert.Single(handler.Calls);
    }

    /// <summary>只有续约可以自动重发。其他变更在写入结果不明确时直接交给调用方处理。</summary>
    [Theory]
    [InlineData("create")]
    [InlineData("edit")]
    [InlineData("remove")]
    public async Task DoesNotReplayInstanceWrites(string operation)
    {
        var handler = new RecordingHandler(_ => HttpStatusCode.ServiceUnavailable);
        using var http = new HttpClient(handler);
        var services = new OrbitClient(http, Nodes).Services;
        await Assert.ThrowsAsync<OrbitException>(() => operation switch
        {
            "create" => services.RegisterAsync(Key),
            "edit" => services.UpdateAsync(Key, new(Weight: 0.5)),
            _ => services.UnregisterAsync(Key)
        });
        Assert.Single(handler.Calls);
    }

    /// <summary>查询响应只解析业务实例。可用区列表、可用状态与分页参数彼此独立。</summary>
    [Fact]
    public async Task DiscoversAvailableInstancesAndPagesThroughTheCatalog()
    {
        var handler = new RecordingHandler(_ => HttpStatusCode.OK)
        {
            JsonBody = i => i == 1 ? """{"items":[""" + Instance + "]}" : """{"total":1,"items":["orders"]}"""
        };
        using var http = new HttpClient(handler);
        var services = new OrbitClient(http, Nodes).Services;
        var host = Assert.Single(await services.DiscoverAsync(Key.Service, "team", "shop", ["east", "west"]));
        var page = await services.ListAsync("team", "shop", page: 1, pageSize: 10);

        Assert.Equal("east", host.Zone);
        Assert.Equal(host.Service, Assert.Single(page.Items));
        Assert.Equal("/api/v1/services/instances", handler.Calls[0].Uri.AbsolutePath);
        Assert.Contains("zones=east%2Cwest", handler.Calls[0].Uri.Query);
        Assert.Contains("availableOnly=true", handler.Calls[0].Uri.Query);
        Assert.Equal("/api/v1/services", handler.Calls[1].Uri.AbsolutePath);
        Assert.Contains("pageSize=10", handler.Calls[1].Uri.Query);
    }

    /// <summary>批量操作共用一个地址，每项的字段与单个实例的接口相同。结果不明确时同样不重发。</summary>
    [Fact]
    public async Task SendsBatchesOnceWithTheSameFieldsAsSingleWrites()
    {
        var handler = new RecordingHandler(i => i <= 2 ? HttpStatusCode.OK : HttpStatusCode.ServiceUnavailable)
        {
            JsonBody = i => i == 1 ? """{"count":1,"items":[""" + Instance + "]}" : """{"count":1,"items":[]}"""
        };
        using var http = new HttpClient(handler);
        var services = new OrbitClient(http, Nodes).Services;
        Assert.Equal("east", Assert.Single(await services.RegisterAllAsync([new(Key, new(Weight: 0))])).Zone);
        Assert.Equal(1, await services.UnregisterAllAsync([new(Key, ExpectedState: "tag")]));
        await Assert.ThrowsAsync<OrbitException>(() => services.UpdateAllAsync([new(Key, new(Enabled: false))]));

        Assert.Equal(3, handler.Calls.Count);
        Assert.All(handler.Calls, call => Assert.Equal("/api/v1/instances/batch", call.Uri.AbsolutePath));
        Assert.Contains("\"action\":\"register\"", handler.Calls[0].Body);
        Assert.Contains("\"weight\":0", handler.Calls[0].Body);
        Assert.Contains("\"expectedState\":\"tag\"", handler.Calls[1].Body);
        Assert.Contains("\"enabled\":false", handler.Calls[2].Body);
        Assert.DoesNotContain("weight", handler.Calls[2].Body);
    }

    /// <summary>服务设置按完整的服务标识读取、保存和移除。</summary>
    [Fact]
    public async Task ReadsAndSavesServiceSettings()
    {
        const string body = """{"namespaceId":"team","group":"shop","service":"orders","protectThreshold":0.5,"description":"订单"}""";
        var handler = new RecordingHandler(_ => HttpStatusCode.OK) { JsonBody = _ => body };
        using var http = new HttpClient(handler);
        var services = new OrbitClient(http, Nodes).Services;
        var settings = await services.GetSettingsAsync("orders", "team", "shop");
        Assert.Equal(new ServiceSettings("orders", 0.5, "team", "shop", "订单"), settings);
        Assert.Equal(settings, await services.SaveSettingsAsync(settings));
        await services.ResetSettingsAsync("orders", "team", "shop");

        Assert.Equal([HttpMethod.Get, HttpMethod.Put, HttpMethod.Delete], handler.Calls.Select(call => call.Method));
        Assert.All(handler.Calls, call => Assert.Equal("/api/v1/services/settings", call.Uri.AbsolutePath));
        Assert.Contains("\"protectThreshold\":0.5", handler.Calls[1].Body);
        Assert.Contains("group=shop", handler.Calls[2].Uri.Query);
    }
}
