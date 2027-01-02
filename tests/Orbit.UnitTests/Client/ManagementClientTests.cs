using System.Net;
using System.Text.Json;
using Orbit.Client;
using Orbit.Client.Configuration;
using Orbit.UnitTests.Support;

namespace Orbit.UnitTests.Client;

/// <summary>验证克隆的两个修订条件、容量单位、在线目录筛选和发送前的参数检查。</summary>
public sealed class ManagementClientTests
{
    private static readonly Uri[] Nodes = [new("https://one.local"), new("https://two.local")];
    private static readonly ConfigKey Source = new("orders", "dev", "blue");
    private static readonly ConfigKey Target = new("checkout", "prod", "green");

    [Theory]
    [InlineData(0, 30, 0)]
    [InlineData(21, 0, 99)]
    public async Task ClonesConfirmedRevisionWithoutSendingBodyText(long baseline, long revision, long approval)
    {
        var handler = new RecordingHandler(_ => HttpStatusCode.OK)
        {
            JsonBody = _ => JsonSerializer.Serialize(new { revision, approvalId = approval })
        };
        using var http = new HttpClient(handler);
        var result = await new OrbitClient(http, Nodes).Configs.CloneAsync(Source, 16, Target, baseline);
        Assert.Equal(new CloneResult(revision, approval), result);
        var request = Assert.Single(handler.Calls);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("/api/v1/configs/clone", request.Uri.PathAndQuery);
        using var doc = JsonDocument.Parse(request.Body!);
        var sent = doc.RootElement;
        Assert.Equal("orders", sent.GetProperty("key").GetString());
        Assert.Equal("dev", sent.GetProperty("namespaceId").GetString());
        Assert.Equal("blue", sent.GetProperty("group").GetString());
        Assert.Equal(16, sent.GetProperty("sourceRevision").GetInt64());
        Assert.Equal("checkout", sent.GetProperty("targetKey").GetString());
        Assert.Equal("prod", sent.GetProperty("targetNamespaceId").GetString());
        Assert.Equal("green", sent.GetProperty("targetGroup").GetString());
        Assert.Equal(baseline, sent.GetProperty("expectedRevision").GetInt64());
        Assert.False(sent.TryGetProperty("content", out _));
    }

    [Fact]
    public async Task DoesNotRetryAmbiguousCloneOrAcceptAmbiguousResult()
    {
        var handler = new RecordingHandler(i => i == 1 ? HttpStatusCode.BadGateway : HttpStatusCode.OK)
        {
            JsonBody = _ => """{"revision":17,"approvalId":18}"""
        };
        using var http = new HttpClient(handler);
        var client = new OrbitClient(http, Nodes).Configs;
        var error = await Assert.ThrowsAsync<OrbitException>(() => client.CloneAsync(Source, 12, Target));
        Assert.Equal(HttpStatusCode.BadGateway, error.StatusCode);
        Assert.Single(handler.Calls);
        await Assert.ThrowsAsync<InvalidDataException>(() => client.CloneAsync(Source, 12, Target));
    }

    [Fact]
    public async Task ReadsAndSetsBothLimitsIncludingZero()
    {
        var handler = new RecordingHandler(_ => HttpStatusCode.OK)
        {
            JsonBody = _ => """{"namespaceId":"prod/blue","maxKeys":0,"maxBytes":4294967296,"usedKeys":2,"usedBytes":23}"""
        };
        using var http = new HttpClient(handler);
        var client = new OrbitClient(http, Nodes).Configs;
        var current = await client.GetQuotaAsync("prod/blue");
        Assert.Equal("/api/v1/configs/quota?namespaceId=prod%2Fblue", handler.Calls[0].Uri.PathAndQuery);
        Assert.Equal(23, current.UsedBytes);
        Assert.Equal(current, await client.SetQuotaAsync(current.NamespaceId, 0, current.MaxBytes));
        var sent = handler.Calls[1];
        Assert.Equal(HttpMethod.Put, sent.Method);
        Assert.Equal("/api/v1/configs/quota", sent.Uri.PathAndQuery);
        using var doc = JsonDocument.Parse(sent.Body!);
        Assert.Equal(0, doc.RootElement.GetProperty("maxKeys").GetInt64());
        Assert.Equal(4294967296L, doc.RootElement.GetProperty("maxBytes").GetInt64());
    }

    [Fact]
    public async Task ListsMatchingSubscriptionsWithoutImplicitAppFilter()
    {
        var handler = new RecordingHandler(_ => HttpStatusCode.OK)
        {
            JsonBody = _ => """
                {"total":21,"page":2,"pageSize":20,"items":[{"id":"s1","namespaceId":"dev","group":"a/b",
                "name":"k&1","kind":"config","appId":"shop","clientId":null,"actor":"bot",
                "nodeId":"n1","connectedAt":123,"lastSeen":125,"protocol":"sse","revision":7,"state":"behind"}],
                "versions":[{"revision":8,"clients":20,"state":"current"},{"revision":null,"clients":1,"state":null}],"latest":8}
                """
        };
        using var http = new HttpClient(handler);
        var directory = new OrbitClient(http, Nodes, appId: "caller").Subscriptions;
        var page = await directory.ListAsync("dev", "config", "a/b", "k&1", "shop", 2, 20);
        Assert.Equal(21, page.Total);
        var row = Assert.Single(page.Items);
        Assert.Equal(("bot", 7L, "behind", 8L), (row.Actor, row.Revision, row.State, page.Latest));
        Assert.Equal([new(8, 20, "current"), new(null, 1)], page.Versions);
        Assert.Equal("/api/v1/subscriptions?namespaceId=dev&kind=config&group=a%2Fb&name=k%261&appId=shop&page=2&pageSize=20",
            handler.Calls[0].Uri.PathAndQuery);
        await directory.ListAsync();
        Assert.DoesNotContain("appId=", handler.Calls[1].Uri.Query);
    }

    [Fact]
    public async Task InvalidManagementParametersNeverReachTheNetwork()
    {
        var handler = new RecordingHandler(_ => HttpStatusCode.OK);
        using var http = new HttpClient(handler);
        var client = new OrbitClient(http, Nodes);
        await Assert.ThrowsAsync<ArgumentException>(() => client.Configs.CloneAsync(Source, 10, Source));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.Configs.CloneAsync(Source, 0, Target));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.Configs.SetQuotaAsync("dev", -1, 0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.Configs.SetQuotaAsync("dev", 0, long.MaxValue));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.Subscriptions.ListAsync(pageSize: 501));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.Subscriptions.ListAsync(kind: "all"));
        Assert.Empty(handler.Calls);
    }

    [Fact]
    public async Task SearchesByBodyAndReturnsTheMatchedLine()
    {
        var handler = new RecordingHandler(_ => HttpStatusCode.OK)
        {
            JsonBody = _ => """
                {"total":1,"items":[{"namespaceId":"dev","group":"blue","key":"orders","format":"yaml","revision":7,"modifiedAt":9,
                 "description":"订单","match":{"line":3,"text":"timeout: 30"}}]}
                """
        };
        using var http = new HttpClient(handler);
        var page = await new OrbitClient(http, Nodes).Configs.SearchAsync(new("dev", Content: "timeout: 3", PageSize: 20));
        Assert.Equal("/api/v1/configs/list?namespaceId=dev&content=timeout%3A%203&page=1&pageSize=20",
            Assert.Single(handler.Calls).Uri.PathAndQuery);
        var item = Assert.Single(page.Items);
        Assert.Equal(("订单", new ConfigMatch(3, "timeout: 30")), (item.Description, item.Match));
    }

    [Fact]
    public async Task DeletesABatchWithRevisionsAndRejectsUnsafeInput()
    {
        var handler = new RecordingHandler(_ => HttpStatusCode.OK) { JsonBody = _ => """{"deleted":2}""" };
        using var http = new HttpClient(handler);
        var client = new OrbitClient(http, Nodes).Configs;
        ConfigCursor[] items = [new(Source, 16), new(Source with { Key = "stock" }, 17)];
        Assert.Equal(2, await client.DeleteAllAsync(items));
        var request = Assert.Single(handler.Calls);
        Assert.Equal((HttpMethod.Post, "/api/v1/configs/delete"), (request.Method, request.Uri.PathAndQuery));
        Assert.Equal("""{"namespaceId":"dev","items":[{"group":"blue","key":"orders","expectedRevision":16},{"group":"blue","key":"stock","expectedRevision":17}]}""",
            request.Body);
        ConfigCursor[][] invalid = [[], [new(Source, 0)], [items[0], new(Target, 3)]];
        foreach (var batch in invalid) await Assert.ThrowsAsync<ArgumentException>(() => client.DeleteAllAsync(batch));
        Assert.Single(handler.Calls);
    }

    [Fact]
    public async Task SavesADescriptionWithoutTouchingTheBody()
    {
        var handler = new RecordingHandler(_ => HttpStatusCode.OK) { JsonBody = _ => """{"description":"用途"}""" };
        using var http = new HttpClient(handler);
        Assert.Equal("用途", await new OrbitClient(http, Nodes).Configs.DescribeAsync(Source, " 用途 "));
        var request = Assert.Single(handler.Calls);
        Assert.Equal((HttpMethod.Put, "/api/v1/configs/description"), (request.Method, request.Uri.PathAndQuery));
        using var doc = JsonDocument.Parse(request.Body!);
        Assert.Equal(["namespaceId", "group", "key", "description"], doc.RootElement.EnumerateObject().Select(p => p.Name));
    }
}
