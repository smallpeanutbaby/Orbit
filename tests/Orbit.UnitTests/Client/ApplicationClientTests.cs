using System.Net;
using System.Text.Json;
using Orbit.Client;
using Orbit.Client.Applications;
using Orbit.UnitTests.Support;

namespace Orbit.UnitTests.Client;

/// <summary>检查应用 SDK 的传输字段、路径编码、条件更新和无正文删除。</summary>
public sealed class ApplicationClientTests
{
    private static readonly Uri Node = new("https://orbit.local:8848");

    [Fact]
    public async Task EditPreservesAssociationsAndSendsOnlyConcurrencyPrecondition()
    {
        const string response = """
            {"namespaceId":"dev/blue","code":"order-api","name":"订单","owner":"小夏",
             "team":"业务","version":"1","description":"入口","accounts":["bot"],"dependsOn":["inventory"],
             "services":[{"group":"shop","service":"order"}],"configs":[{"group":"shop","key":"timeouts"}],
             "updatedAt":500,"stateTag":"v1"}
            """;
        var handler = new RecordingHandler(i => i == 4 ? HttpStatusCode.NoContent : HttpStatusCode.OK)
        {
            JsonBody = i => i switch
            {
                1 => $$"""{"items":[{{response}}],"edges":[{"source":"order-api","target":"inventory"}]}""",
                2 => $$"""
                    {"application":{{response}},"instances":[],"configs":[],"releases":[],
                     "accounts":[{"username":"bot","enabled":true,"hasCredential":true}],"dependents":["front"]}
                    """,
                _ => response.Replace("\"v1\"", "\"v2\"")
            }
        };
        using var http = new HttpClient(handler);
        var client = new OrbitClient(http, [Node]).Applications;
        var graph = await client.ListAsync("dev/blue");
        Assert.Equal("inventory", Assert.Single(graph.Edges).Target);
        var app = Assert.Single(graph.Items);
        var detail = await client.GetAsync(app.Code, app.NamespaceId);
        Assert.True(Assert.Single(detail.Accounts).Enabled);
        var saved = await client.SaveAsync(detail.Application with { Version = "2" });
        using var document = JsonDocument.Parse(handler.Calls[2].Body!);
        var sent = document.RootElement;
        Assert.Equal(HttpMethod.Put, handler.Calls[2].Method);
        Assert.Equal("2", sent.GetProperty("version").GetString());
        Assert.Equal("order", sent.GetProperty("services")[0].GetProperty("service").GetString());
        Assert.Equal("timeouts", sent.GetProperty("configs")[0].GetProperty("key").GetString());
        Assert.Equal("v1", sent.GetProperty("expectedState").GetString());
        Assert.False(sent.TryGetProperty("updatedAt", out _));
        Assert.False(sent.TryGetProperty("stateTag", out _));
        await client.DeleteAsync(saved);
        Assert.Equal(HttpMethod.Delete, handler.Calls[3].Method);
        Assert.Equal("/api/v1/applications/order-api?namespaceId=dev%2Fblue&expectedState=v2",
            handler.Calls[3].Uri.PathAndQuery);
    }

    [Fact]
    public async Task CreateOmitsExpectedStateAndRejectsUnconditionalDelete()
    {
        var handler = new RecordingHandler(_ => HttpStatusCode.Conflict);
        using var http = new HttpClient(handler);
        var client = new OrbitClient(http, [Node]).Applications;
        var draft = new ApplicationInfo("shop", "商城", "小李") { Services = [new("orders")] };
        await Assert.ThrowsAsync<OrbitException>(() => client.SaveAsync(draft));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => client.DeleteAsync(draft));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => client.GetAsync("shop/a"));
        using var body = JsonDocument.Parse(Assert.Single(handler.Calls).Body!);
        Assert.False(body.RootElement.TryGetProperty("expectedState", out _));
        Assert.Equal("DEFAULT_GROUP", body.RootElement.GetProperty("services")[0].GetProperty("group").GetString());
    }
}
