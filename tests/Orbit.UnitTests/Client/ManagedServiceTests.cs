using System.Net;
using System.Text.Json;
using Orbit.Client;
using Orbit.Client.Services;
using Orbit.UnitTests.Support;

namespace Orbit.UnitTests.Client;

/// <summary>托管租约的重建、并发释放和订阅恢复必须符合手工调用相同的条件写入规则。</summary>
public sealed class ManagedServiceTests
{
    private static readonly Uri[] Nodes = [new("https://one.local")];
    private static readonly InstanceKey Key = new("orders", "127.0.0.1", 8080);
    private const string Host = """
        {"namespaceId":"public","service":"orders","group":"DEFAULT_GROUP","zone":"DEFAULT",
         "ip":"127.0.0.1","port":8080,"weight":1,"enabled":true,"ephemeral":true,
         "healthy":true,"metadata":{},"lastBeat":777,"stateTag":"tag-a"}
        """;

    /// <summary>故障后先续约，租约确实缺失才重建。第二次续约和退出清理均使用新的状态标记。</summary>
    [Fact]
    public async Task RecoversExpiredLeaseAndDisposesOnce()
    {
        var resumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new RecordingHandler(i => i switch
        {
            2 => HttpStatusCode.ServiceUnavailable,
            3 => HttpStatusCode.NotFound,
            6 => HttpStatusCode.NoContent,
            _ => HttpStatusCode.OK
        })
        {
            JsonBody = i =>
            {
                if (i == 5) resumed.TrySetResult();
                return i switch
                {
                    4 => Host.Replace("tag-a", "tag-b"),
                    5 => """{"intervalMs":60000}""",
                    _ => Host
                };
            }
        };
        using var http = new HttpClient(handler);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var lease = await new OrbitClient(http, Nodes).Services.MaintainAsync(Key, ct: stop.Token);
        await resumed.Task.WaitAsync(stop.Token);
        stop.Cancel();
        await lease.Completion.WaitAsync(TimeSpan.FromSeconds(2));
        await Task.WhenAll(lease.DisposeAsync().AsTask(), lease.DisposeAsync().AsTask());

        Assert.Equal("tag-b", lease.Current.StateTag);
        Assert.Equal(6, handler.Calls.Count);
        Assert.Equal(handler.Calls[0].Body, handler.Calls[3].Body);
        using var json = JsonDocument.Parse(handler.Calls[0].Body!);
        Assert.True(json.RootElement.GetProperty("metadata").TryGetProperty("orbit.registration", out _));
        Assert.Contains("tag-a", handler.Calls[1].Body);
        Assert.Contains("tag-b", handler.Calls[4].Body);
        Assert.Equal(HttpMethod.Delete, handler.Calls.Last().Method);
        Assert.Contains("expectedState=tag-b", handler.Calls.Last().Uri.Query);
    }

    /// <summary>状态冲突时不给他人的实例续约、覆盖设置或强制注销。</summary>
    [Fact]
    public async Task EndsSessionOnConflict()
    {
        var handler = new RecordingHandler(i => i == 1 ? HttpStatusCode.Created : HttpStatusCode.Conflict)
        {
            JsonBody = _ => Host
        };
        using var http = new HttpClient(handler);
        var services = new OrbitClient(http, Nodes).Services;
        await Assert.ThrowsAsync<ArgumentException>(() => services.MaintainAsync(Key, new(Ephemeral: false)));
        await Assert.ThrowsAsync<ArgumentException>(() => services.MaintainAsync(Key,
            new(Metadata: new Dictionary<string, string> { ["orbit.registration"] = "x" })));
        var lease = await services.MaintainAsync(Key);
        var error = await Assert.ThrowsAsync<OrbitException>(() => lease.Completion);
        Assert.Equal(HttpStatusCode.Conflict, error.StatusCode);
        await Assert.ThrowsAsync<OrbitException>(() => lease.DisposeAsync().AsTask());
        Assert.Equal(2, handler.Calls.Count);
    }

    /// <summary>普通心跳不触发事件，健康变化和断线恢复必须触发。取消读取后不得再发请求。</summary>
    [Fact]
    public async Task SubscribesAcrossOutagesAndStopsOnCancellation()
    {
        var handler = new RecordingHandler(i => i == 4 ? HttpStatusCode.BadGateway : HttpStatusCode.OK)
        {
            JsonBody = i => """{"items":[""" + (i switch
            {
                2 => Host.Replace("777", "888"),
                3 => Host.Replace("\"healthy\":true", "\"healthy\":false"),
                _ => Host
            }) + "]}"
        };
        using var http = new HttpClient(handler);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var watch = new OrbitClient(http, Nodes).Services.SubscribeAsync("orders", availableOnly: false,
            interval: TimeSpan.FromMilliseconds(100), ct: stop.Token).GetAsyncEnumerator();
        Assert.True(await watch.MoveNextAsync());
        Assert.True(Assert.Single(watch.Current.Value).Healthy);
        Assert.True(await watch.MoveNextAsync());
        Assert.False(Assert.Single(watch.Current.Value).Healthy);
        Assert.True(await watch.MoveNextAsync());
        Assert.True(watch.Current.IsStale);
        Assert.Empty(watch.Current.Value);
        Assert.True(await watch.MoveNextAsync());
        Assert.False(watch.Current.IsStale);
        Assert.Single(watch.Current.Value);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => watch.MoveNextAsync().AsTask());
        Assert.Equal(5, handler.Calls.Count);
    }
}
