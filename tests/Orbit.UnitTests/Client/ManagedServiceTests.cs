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

    /// <summary>单次停机或服务端错误只让路由暂停一轮。下一轮换节点恢复，不能永久结束轮询。</summary>
    [Theory]
    [InlineData(499)]
    [InlineData(500)]
    public async Task PollingRecoversOnAnotherNodeAfterServerErrors(int status)
    {
        var handler = new RecordingHandler(i => i == 2 ? (HttpStatusCode)status : HttpStatusCode.OK)
        {
            JsonBody = _ => """{"items":[""" + Host + "]}"
        };
        using var http = new HttpClient(handler);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var client = new OrbitClient(http, [new("https://one.local"), new("https://two.local")]);
        await using var watch = client.Services.SubscribeAsync("orders",
            interval: TimeSpan.FromMilliseconds(100), ct: stop.Token).GetAsyncEnumerator();
        foreach (var stale in new[] { false, true, false })
        {
            Assert.True(await watch.MoveNextAsync());
            Assert.Equal(stale, watch.Current.IsStale);
            Assert.Equal(stale ? 0 : 1, watch.Current.Value.Count);
        }
        Assert.Equal(new[] { "one.local", "one.local", "two.local" }, handler.Calls.Select(call => call.Uri.Host));
    }

    private const string Generation = "7ee9c3ae293848dc8150e2a64736bfe8";
    private static string ManagedHost(string state, string generation = Generation) =>
        Host.Replace("tag-a", state).Replace("{}", "{\"orbit.registration\":\"" + generation + "\"}");

    /// <summary>续约和注销之间管理端可能多次调权，两步都要在原代次上重新取得状态标记并执行条件写入。</summary>
    [Fact]
    public async Task RefreshesOnlyTheOwnedGenerationForRenewalAndDisposal()
    {
        var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new RecordingHandler(i => i switch
        {
            1 => HttpStatusCode.Created,
            2 or 5 => HttpStatusCode.Conflict,
            7 => HttpStatusCode.NoContent,
            _ => HttpStatusCode.OK
        })
        {
            JsonBody = i =>
            {
                if (i == 4) accepted.TrySetResult();
                return i switch
                {
                    1 => ManagedHost("initial"),
                    3 => ManagedHost("edited"),
                    4 => """{"intervalMs":60000}""",
                    6 => ManagedHost("disabled"),
                    _ => "{}"
                };
            }
        };
        using var http = new HttpClient(handler);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var lease = await new OrbitClient(http, Nodes).Services.MaintainAsync(Key, ct: stop.Token);
        await accepted.Task.WaitAsync(stop.Token);
        Assert.Equal("edited", lease.Current.StateTag);
        await lease.DisposeAsync();
        Assert.Equal(7, handler.Calls.Count);
        Assert.Equal(HttpMethod.Get, handler.Calls[2].Method);
        Assert.Contains("edited", handler.Calls[3].Body);
        Assert.Contains("expectedState=edited", handler.Calls[4].Uri.Query);
        Assert.Equal(HttpMethod.Get, handler.Calls[5].Method);
        Assert.Contains("expectedState=disabled", handler.Calls[6].Uri.Query);
    }

    /// <summary>登记落后的节点误报实例不存在时，重新注册会得到冲突。核对代次后继续续约，地址属于其他注册时才结束。</summary>
    [Theory]
    [InlineData(Generation, true)]
    [InlineData("9124addb8bbc474d99685785144d5479", false)]
    public async Task ChecksTheOwnerBeforeGivingUpAfterAMissingLease(string owner, bool kept)
    {
        var renewed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new RecordingHandler(i => i switch
        {
            1 => HttpStatusCode.Created,
            2 => HttpStatusCode.NotFound,
            3 => HttpStatusCode.Conflict,
            _ => HttpStatusCode.OK
        })
        {
            JsonBody = i =>
            {
                if (i == 5) renewed.TrySetResult();
                return i switch
                {
                    1 => ManagedHost("initial"),
                    4 => ManagedHost("edited", owner),
                    5 => """{"intervalMs":60000}""",
                    _ => "{}"
                };
            }
        };
        using var http = new HttpClient(handler);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var lease = await new OrbitClient(http, Nodes).Services.MaintainAsync(Key, ct: stop.Token);
        if (!kept)
        {
            var error = await Assert.ThrowsAsync<OrbitException>(() => lease.Completion.WaitAsync(stop.Token));
            Assert.Equal((HttpStatusCode.Conflict, 4), (error.StatusCode, handler.Calls.Count));
            return;
        }
        await renewed.Task.WaitAsync(stop.Token);
        Assert.Equal(HttpMethod.Get, handler.Calls[3].Method);
        Assert.Contains("edited", handler.Calls[4].Body);
        await lease.DisposeAsync();
    }

    /// <summary>同名换代、手工重注册和持久实例都不属于旧客户端。读取后不再续约或删除。</summary>
    [Theory]
    [InlineData("manual")]
    [InlineData("new-owner")]
    [InlineData("persistent")]
    public async Task NeverAdoptsAReplacementAfterConflict(string replacement)
    {
        var next = replacement switch
        {
            "manual" => Host,
            "new-owner" => ManagedHost("next", "9124addb8bbc474d99685785144d5479"),
            _ => ManagedHost("next").Replace("\"ephemeral\":true", "\"ephemeral\":false")
        };
        var handler = new RecordingHandler(i => i == 2 ? HttpStatusCode.Conflict : HttpStatusCode.OK)
        {
            JsonBody = i => i == 1 ? ManagedHost("initial") : next
        };
        using var http = new HttpClient(handler);
        var lease = await new OrbitClient(http, Nodes).Services.MaintainAsync(Key);
        await Assert.ThrowsAsync<OrbitException>(() => lease.Completion);
        await Assert.ThrowsAsync<OrbitException>(() => lease.DisposeAsync().AsTask());
        Assert.Equal(3, handler.Calls.Count);
        Assert.Equal(HttpMethod.Get, handler.Calls[^1].Method);
        Assert.Equal("initial", lease.Current.StateTag);
    }

    /// <summary>限流、停机与服务端内部错误只推迟续约。下一轮改用其他节点，并继续携带原状态标记。</summary>
    [Theory]
    [InlineData(408)]
    [InlineData(429)]
    [InlineData(499)]
    [InlineData(500)]
    public async Task KeepsRenewingOnAnotherNodeAfterServerErrors(int status)
    {
        var renewed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new RecordingHandler(i => i switch
        {
            2 => (HttpStatusCode)status,
            4 => HttpStatusCode.NoContent,
            _ => HttpStatusCode.OK
        })
        {
            JsonBody = i =>
            {
                if (i == 3) renewed.TrySetResult();
                return i == 3 ? """{"intervalMs":60000}""" : Host;
            }
        };
        using var http = new HttpClient(handler);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var lease = await new OrbitClient(http, [Nodes[0], new("https://two.local")]).Services.MaintainAsync(Key, ct: stop.Token);
        await renewed.Task.WaitAsync(stop.Token);
        Assert.False(lease.Completion.IsCompleted);
        await lease.DisposeAsync();
        Assert.Equal(["one.local", "one.local", "two.local", "two.local"], handler.Calls.Select(c => c.Uri.Host));
        Assert.Contains("tag-a", handler.Calls[2].Body);
    }

    /// <summary>授权被撤销不会自行恢复，续约必须立即停止并报告。</summary>
    [Fact]
    public async Task StopsRenewingWhenAccessIsDenied()
    {
        var handler = new RecordingHandler(i => i == 1 ? HttpStatusCode.Created : HttpStatusCode.Forbidden)
        {
            JsonBody = _ => Host
        };
        using var http = new HttpClient(handler);
        var lease = await new OrbitClient(http, Nodes).Services.MaintainAsync(Key);
        var error = await Assert.ThrowsAsync<OrbitException>(() => lease.Completion.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(HttpStatusCode.Forbidden, error.StatusCode);
        Assert.Equal(2, handler.Calls.Count);
    }

    /// <summary>崩溃前的租约仍在时只读等待，暂时错误不中断等待。确认过期后才发出第二次注册。</summary>
    [Fact]
    public async Task WaitsForTheCrashedLeaseBeforeRegisteringAgain()
    {
        var handler = new RecordingHandler(i => i switch
        {
            1 => HttpStatusCode.Conflict,
            2 => HttpStatusCode.InternalServerError,
            4 => HttpStatusCode.NotFound,
            5 => HttpStatusCode.Created,
            _ => HttpStatusCode.OK
        })
        {
            JsonBody = i => i == 6 ? """{"intervalMs":60000}""" : i == 5 ? Host.Replace("tag-a", "tag-b") : Host
        };
        using var http = new HttpClient(handler);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var lease = await new OrbitClient(http, Nodes).Services.MaintainAsync(Key, null, TimeSpan.FromSeconds(10), stop.Token);
        Assert.Equal("tag-b", lease.Current.StateTag);
        Assert.Equal([HttpMethod.Post, HttpMethod.Get, HttpMethod.Get, HttpMethod.Get, HttpMethod.Post],
            handler.Calls.Take(5).Select(c => c.Method));
        Assert.Equal(handler.Calls[0].Body, handler.Calls[4].Body);
        await lease.DisposeAsync();
    }

    /// <summary>首次注册遇到不可用的节点时，允许等待的调用依次改用其他节点，不等待的调用立即报告，但下次从另一个节点开始。</summary>
    [Fact]
    public async Task FirstRegistrationTriesEveryNode()
    {
        var handler = new RecordingHandler(i => i == 4 ? HttpStatusCode.Created : HttpStatusCode.ServiceUnavailable) { JsonBody = _ => Host };
        using var http = new HttpClient(handler);
        var services = new OrbitClient(http, [Nodes[0], new("https://two.local")]).Services;
        await Assert.ThrowsAsync<OrbitException>(() => services.MaintainAsync(Key));
        await Assert.ThrowsAsync<OrbitException>(() => services.MaintainAsync(Key, null, TimeSpan.FromSeconds(1), default));
        Assert.Equal(["one.local", "two.local", "one.local"], handler.Calls.Select(call => call.Uri.Host));

        var lease = await services.MaintainAsync(Key, null, TimeSpan.FromSeconds(1), default);
        Assert.Equal("two.local", handler.Calls[3].Uri.Host);
        await Assert.ThrowsAsync<OrbitException>(() => lease.DisposeAsync().AsTask());
    }

    /// <summary>只有地址被占用才值得等待旧租约到期，其他冲突立即交给调用方。</summary>
    [Fact]
    public async Task DoesNotWaitForUnrelatedConflicts()
    {
        var handler = new RecordingHandler(_ => HttpStatusCode.Conflict)
        {
            JsonBody = _ => """{"status":409,"detail":"入口不匹配","code":"cluster_mismatch"}"""
        };
        using var http = new HttpClient(handler);
        var error = await Assert.ThrowsAsync<OrbitException>(() => new OrbitClient(http, Nodes).Services
            .MaintainAsync(Key, null, TimeSpan.FromSeconds(30), CancellationToken.None));
        Assert.Equal(OrbitErrorCodes.ClusterMismatch, error.Code);
        Assert.Single(handler.Calls);
    }

    /// <summary>未设时限时保持单次创建。持久实例不会过期，活跃实例超出时限，两者都返回原始冲突且不覆盖。</summary>
    [Theory]
    [InlineData("no-wait", 0, 1, 1)]
    [InlineData("persistent", 10_000, 2, 2)]
    [InlineData("alive", 300, 2, 3)]
    public async Task ReportsTheOriginalConflictWithoutTakingOver(string occupant, int waitMs, int least, int most)
    {
        var handler = new RecordingHandler(i => i == 1 ? HttpStatusCode.Conflict : HttpStatusCode.OK)
        {
            JsonBody = _ => occupant == "persistent" ? Host.Replace("\"ephemeral\":true", "\"ephemeral\":false") : Host
        };
        using var http = new HttpClient(handler);
        var services = new OrbitClient(http, Nodes).Services;
        var error = await Assert.ThrowsAsync<OrbitException>(() =>
            services.MaintainAsync(Key, null, TimeSpan.FromMilliseconds(waitMs), CancellationToken.None));
        Assert.Equal(HttpStatusCode.Conflict, error.StatusCode);
        // 时限将尽时只允许再查一次，不能因剩余时间不足 1 毫秒而连续请求。
        Assert.InRange(handler.Calls.Count, least, most);
        Assert.Single(handler.Calls, c => c.Method == HttpMethod.Post);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            services.MaintainAsync(Key, null, TimeSpan.FromMilliseconds(-1), CancellationToken.None));
    }
}
