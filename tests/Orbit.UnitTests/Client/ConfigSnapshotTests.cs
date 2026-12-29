using System.Net;
using System.Text.Json;
using Orbit.Client;
using Orbit.Client.Configuration;
using Orbit.UnitTests.Support;

namespace Orbit.UnitTests.Client;

/// <summary>验证配置读写的版本约束、变更通知以及 JSON 原生类型。</summary>
public sealed class ConfigSnapshotTests
{
    private const string Snapshot = """
        {"namespaceId":"test","group":"my group","key":"a+b & c","format":"text",
         "content":"原样返回\n","revision":42,"modifiedAt":12345}
        """;
    private static readonly ConfigKey Key = new("a+b & c", "test", "my group");
    private static readonly Uri[] Nodes = [new("https://one.local"), new("https://two.local")];

    /// <summary>首节点失败后从备用节点取得完整版本，键的特殊字符只编码一次。</summary>
    [Fact]
    public async Task ReadsBodyAndVersionFromTheSuccessfulNode()
    {
        var handler = new RecordingHandler(i => i == 1 ? HttpStatusCode.BadGateway : HttpStatusCode.OK)
        {
            JsonBody = i => i == 1 ? "gateway failure" : Snapshot
        };
        using var http = new HttpClient(handler);
        var snapshot = await new OrbitClient(http, Nodes).Configs.GetAsync(Key);

        Assert.Equal(42, snapshot.Revision);
        Assert.Equal(12345, snapshot.ModifiedAt);
        Assert.Equal("原样返回\n", snapshot.Content);
        Assert.DoesNotContain(snapshot.Content, snapshot.ToString());
        var request = handler.Calls.Last();
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal(Nodes[1].Host, request.Uri.Host);
        Assert.Equal("/api/v1/configs", request.Uri.AbsolutePath);
        Assert.Contains("key=a%2Bb%20%26%20c", request.Uri.Query);
        Assert.Contains("group=my%20group", request.Uri.Query);
        Assert.Contains("namespaceId=test", request.Uri.Query);
    }

    /// <summary>发布直接返回提交版本。删除必须携带同一个版本，且能处理没有正文的成功响应。</summary>
    [Fact]
    public async Task PublishAndDeleteUseTheSameRevisionWithoutReadBack()
    {
        var handler = new RecordingHandler(i => i == 1 ? HttpStatusCode.OK : HttpStatusCode.NoContent)
        {
            JsonBody = _ => Snapshot
        };
        using var http = new HttpClient(handler);
        var configs = new OrbitClient(http, Nodes).Configs;
        var published = await configs.PutAsync(Key, "原样返回\n", expectedRevision: 0);
        await configs.DeleteAsync(Key, published.Revision);

        Assert.Collection(handler.Calls, write =>
        {
            Assert.Equal(HttpMethod.Put, write.Method);
            Assert.Equal("application/json", write.MediaType);
            Assert.Empty(write.Uri.Query);
            using var json = JsonDocument.Parse(write.Body!);
            Assert.Equal(0, json.RootElement.GetProperty("expectedRevision").GetInt64());
            Assert.Equal(Key.Key, json.RootElement.GetProperty("key").GetString());
            Assert.Equal(published.Content, json.RootElement.GetProperty("content").GetString());
        }, delete =>
        {
            Assert.Equal(HttpMethod.Delete, delete.Method);
            Assert.Null(delete.Body);
            Assert.Contains("expectedRevision=42", delete.Uri.Query);
        });
    }

    /// <summary>冲突或服务不可用时不能直接重发写入，防止意外覆盖其他编辑者的版本。</summary>
    [Theory]
    [InlineData(409)]
    [InlineData(503)]
    public async Task NeverReplaysConfigWrites(int status)
    {
        var handler = new RecordingHandler(_ => (HttpStatusCode)status);
        using var http = new HttpClient(handler);
        var configs = new OrbitClient(http, Nodes).Configs;
        var error = await Assert.ThrowsAsync<OrbitException>(() => configs.PutAsync(Key, "new", expectedRevision: 1));
        Assert.Equal((HttpStatusCode)status, error.StatusCode);
        Assert.Single(handler.Calls);
    }

    /// <summary>无效修订号或不一致的键不能作为后续条件更新的依据。</summary>
    [Theory]
    [InlineData("42", "0")]
    [InlineData("42", "-1")]
    [InlineData("test", "other")]
    public async Task RejectsInconsistentMetadata(string original, string replacement)
    {
        var handler = new RecordingHandler(_ => HttpStatusCode.OK)
        {
            JsonBody = _ => Snapshot.Replace(original, replacement, StringComparison.Ordinal)
        };
        using var http = new HttpClient(handler);
        var configs = new OrbitClient(http, Nodes).Configs;
        await Assert.ThrowsAsync<InvalidDataException>(() => configs.GetAsync(Key));
        Assert.Single(handler.Calls);
    }

    /// <summary>缺失配置应保留 HTTP 404，不能当作正文为空的有效配置。</summary>
    [Fact]
    public async Task MissingConfigUsesDefaultScopeAndPreservesNotFound()
    {
        var handler = new RecordingHandler(_ => HttpStatusCode.NotFound);
        using var http = new HttpClient(handler);
        var configs = new OrbitClient(http, Nodes).Configs;
        var error = await Assert.ThrowsAsync<OrbitException>(() => configs.GetAsync(new("orders.json")));
        Assert.Equal(HttpStatusCode.NotFound, error.StatusCode);
        var request = Assert.Single(handler.Calls);
        Assert.Contains("group=DEFAULT_GROUP", request.Uri.Query);
        Assert.Contains("namespaceId=public", request.Uri.Query);
    }

    /// <summary>历史版本可直接作为监听起点，删除通知携带删除标志与零修订号。</summary>
    [Fact]
    public async Task HistoryAndWatchUseRevisionCursors()
    {
        var handler = new RecordingHandler(_ => HttpStatusCode.OK)
        {
            JsonBody = i => i == 1 ? """{"items":[""" + Snapshot + "]}" :
                """{"changes":[{"namespaceId":"test","group":"my group","key":"a+b & c","revision":0,"deleted":true}]}"""
        };
        using var http = new HttpClient(handler);
        var configs = new OrbitClient(http, Nodes).Configs;
        var old = Assert.Single(await configs.HistoryAsync(Key));
        var change = Assert.Single(await configs.WatchAsync([new(Key, old.Revision)], timeoutMs: 1200));

        Assert.True(change.Deleted);
        Assert.Equal(0, change.Revision);
        Assert.Equal("/api/v1/configs/history", handler.Calls[0].Uri.AbsolutePath);
        var watch = handler.Calls[1];
        Assert.Equal(HttpMethod.Post, watch.Method);
        Assert.Equal("/api/v1/configs/watch", watch.Uri.AbsolutePath);
        using var json = JsonDocument.Parse(watch.Body!);
        Assert.Equal(1200, json.RootElement.GetProperty("timeoutMs").GetInt32());
        var probe = json.RootElement.GetProperty("items")[0];
        Assert.Equal(Key.Key, probe.GetProperty("key").GetString());
        Assert.Equal(42, probe.GetProperty("revision").GetInt64());
    }
}
