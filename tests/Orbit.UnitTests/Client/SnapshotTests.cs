using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Orbit.Client;
using Orbit.Client.Configuration;
using Orbit.Client.Snapshots;
using Orbit.UnitTests.Support;

namespace Orbit.UnitTests.Client;

/// <summary>将离线读取和节点身份校验放在同一条真实序列化链路中，检查降级不会跨越查询边界。</summary>
public sealed class SnapshotTests : IDisposable
{
    private const string Identity = """{"clusterId":"alpha","nodeId":"one","version":"0.0.1"}""";
    private const string Content = """
        {"namespaceId":"public","group":"DEFAULT_GROUP","key":"config","format":"text",
         "content":"sensitive-value","revision":5,"modifiedAt":1000}
        """;
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("orbit-sdk-");
    private static readonly Uri[] Nodes = [new("https://first.local"), new("https://other.local")];
    private static readonly ConfigKey Config = new("config");

    /// <summary>每项测试独占目录，清理本机加密文件。</summary>
    public void Dispose() => _directory.Delete(recursive: true);

    private sealed class TestClock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>先排除错误集群，写请求只发往验证过的节点，不能因为上次成功就跳过复核。</summary>
    [Fact]
    public async Task DoesNotSendBusinessWritesToWrongCluster()
    {
        var handler = new RecordingHandler(_ => HttpStatusCode.OK)
        {
            JsonBody = i => i switch
            {
                2 => Identity,
                3 => Content,
                _ => Identity.Replace("alpha", "beta")
            }
        };
        using var http = new HttpClient(handler);
        var api = new OrbitClient(http, Nodes, "reader", "secret", expectedClusterId: "alpha").Configs;
        await api.PutAsync(Config, "sensitive-value");
        await Assert.ThrowsAsync<InvalidDataException>(() => api.GetAsync(Config));
        var write = Assert.Single(handler.Calls, call => call.Method == HttpMethod.Put);
        Assert.Equal(Nodes[1].Host, write.Uri.Host);
        Assert.All(handler.Calls.Where(call => call.Method == HttpMethod.Get), call =>
        {
            Assert.Equal("/api/v1/identity", call.Uri.AbsolutePath);
            Assert.Equal("Basic cmVhZGVyOnNlY3JldA==", call.Auth);
        });
        Assert.Equal(5, handler.Calls.Count);
    }

    /// <summary>读取和长轮询携带相同的标签，写错的标签在创建客户端时就报错。</summary>
    [Fact]
    public async Task LabelsAccompanyReadsAndWatches()
    {
        var handler = new RecordingHandler(_ => HttpStatusCode.OK)
        {
            JsonBody = i => i switch { 2 => Content, 4 => """{"changes":[]}""", _ => Identity }
        };
        using var http = new HttpClient(handler);
        var api = new OrbitClient(http, Nodes, "reader", "a", "alpha", labels: new Dictionary<string, string> { ["region"] = "hz" }).Configs;
        var current = await api.GetAsync(Config);
        await api.WatchAsync([new(Config, current.Revision)]);
        Assert.Contains("labels=region%3Dhz", handler.Calls[1].Uri.Query);
        using var watch = JsonDocument.Parse(handler.Calls[3].Body!);
        Assert.Equal("hz", watch.RootElement.GetProperty("labels").GetProperty("region").GetString());
        foreach (var name in new[] { "", "a=b", "a,b", new string('x', 65) })
            Assert.Throws<ArgumentException>(() => new OrbitClient(http, Nodes, labels: new Dictionary<string, string> { [name] = "hz" }));
    }

    /// <summary>配置读取与长轮询按同一个客户端身份选择灰度版本，快照在重启后仍可使用。</summary>
    [Fact]
    public async Task EncryptedCacheExpiresAtDeadlineAndSeparatesIdentities()
    {
        var clock = new TestClock();
        var options = new SnapshotOptions(_directory.FullName, _key, TimeSpan.FromSeconds(10), clock);
        var handler = new RecordingHandler(i => i > 4 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK)
        {
            JsonBody = i => i switch { 2 => Content, 4 => """{"changes":[]}""", _ => Identity }
        };
        using var http = new HttpClient(handler);
        ConfigClient Open(string password = "a", string cluster = "alpha", string client = "tier A") =>
            new OrbitClient(http, Nodes, "reader", password, cluster, options, client).Configs;
        var api = Open();
        var fresh = await api.ReadAsync(Config);
        Assert.False(fresh.IsStale);
        await api.WatchAsync([new(Config, fresh.Value.Revision)]);
        Assert.Contains("clientId=tier%20A", handler.Calls[1].Uri.Query);
        using var watch = JsonDocument.Parse(handler.Calls[3].Body!);
        Assert.Equal("tier A", watch.RootElement.GetProperty("clientId").GetString());
        var file = Assert.Single(_directory.GetFiles());
        Assert.DoesNotContain("config", file.Name);
        var bytes = await File.ReadAllBytesAsync(file.FullName);
        Assert.DoesNotContain("sensitive-value", Encoding.UTF8.GetString(bytes));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file.FullName));

        clock.Now = clock.Now.AddSeconds(9);
        var old = await Open().ReadAsync(Config);
        Assert.True(old.IsStale);
        Assert.Equal(fresh.CapturedAt, old.CapturedAt);
        Assert.Equal(fresh.Value, old.Value);
        await Assert.ThrowsAsync<OrbitException>(() => Open(password: "b").ReadAsync(Config));
        await Assert.ThrowsAsync<OrbitException>(() => Open(cluster: "beta").ReadAsync(Config));
        await Assert.ThrowsAsync<OrbitException>(() => Open(client: "tier B").ReadAsync(Config));
        await Assert.ThrowsAsync<OrbitException>(() => Open().GetAsync(Config));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Open().ReadAsync(Config, new CancellationToken(canceled: true)));

        clock.Now = clock.Now.AddSeconds(1);
        await Assert.ThrowsAsync<OrbitException>(() => Open().ReadAsync(Config));
        clock.Now = fresh.CapturedAt.AddSeconds(-1);
        await Assert.ThrowsAsync<OrbitException>(() => Open().ReadAsync(Config));
        clock.Now = fresh.CapturedAt;
        bytes[^1] ^= 1;
        await File.WriteAllBytesAsync(file.FullName, bytes);
        await Assert.ThrowsAsync<OrbitException>(() => Open().ReadAsync(Config));
    }

    /// <summary>某个节点只能返回副本时改用其他节点。都只有副本时取较新的一份，标为旧数据且不写入本地。</summary>
    [Fact]
    public async Task ServerCopiesAreUsedOnlyWhenNoNodeHasCurrentData()
    {
        var clock = new TestClock();
        var older = DateTimeOffset.FromUnixTimeMilliseconds(clock.Now.ToUnixTimeMilliseconds()).AddMinutes(-2);
        var handler = new RecordingHandler(_ => HttpStatusCode.OK)
        {
            JsonBody = _ => Content,
            CapturedAt = i => i switch { 1 or 3 => older, 4 => older.AddMinutes(1), > 4 => older, _ => null }
        };
        using var http = new HttpClient(handler);
        var api = new OrbitClient(http, Nodes).Configs;
        Assert.Null((await api.GetAsync(Config)).CapturedAt);
        Assert.Equal(["first.local", "other.local"], handler.Calls.Select(call => call.Uri.Host));

        var copy = await api.ReadAsync(Config);
        Assert.True(copy.IsStale);
        Assert.Equal(older.AddMinutes(1), copy.CapturedAt);
        Assert.Equal(4, handler.Calls.Count);

        // 应用设定的最长有效期对服务端副本同样有效。
        ConfigClient Limited(TimeSpan limit) => new OrbitClient(new HttpClient(new RecordingHandler(_ => HttpStatusCode.OK)
        {
            JsonBody = i => i % 2 == 1 ? Identity : Content, CapturedAt = i => i % 2 == 1 ? null : older
        }), [Nodes[0]], "reader", "a", "alpha", new SnapshotOptions(_directory.FullName, _key, limit, clock)).Configs;
        Assert.True((await Limited(TimeSpan.FromMinutes(5)).ReadAsync(Config)).IsStale);
        Assert.Empty(_directory.GetFiles());
        var error = await Assert.ThrowsAsync<OrbitException>(() => Limited(TimeSpan.FromMinutes(1)).ReadAsync(Config));
        Assert.Equal("storage_unavailable", error.Code);
    }

    /// <summary>权限丢失或资源已删除时不可降级，随后发生网络错误也不能使用旧副本。</summary>
    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(404)]
    public async Task DefinitiveErrorInvalidatesSnapshot(int status)
    {
        var handler = new RecordingHandler(i => i switch
        {
            4 => (HttpStatusCode)status,
            > 4 => HttpStatusCode.BadGateway,
            _ => HttpStatusCode.OK
        })
        {
            JsonBody = i => i == 2 ? Content : Identity
        };
        using var http = new HttpClient(handler);
        var api = new OrbitClient(http, Nodes, expectedClusterId: "alpha",
            snapshots: new(_directory.FullName, _key, TimeSpan.FromMinutes(1))).Configs;
        await api.ReadAsync(Config);
        var error = await Assert.ThrowsAsync<OrbitException>(() => api.ReadAsync(Config));
        Assert.Equal((HttpStatusCode)status, error.StatusCode);
        Assert.Empty(_directory.GetFiles());
        await Assert.ThrowsAsync<OrbitException>(() => api.ReadAsync(Config));
    }

    /// <summary>首次通知只报告当前版本。与本地副本一致时保留，已更新或删除时作废，断网后不能读到已知的旧值。</summary>
    [Theory]
    [InlineData(true, 5)]
    [InlineData(true, 6)]
    [InlineData(true, 0)]
    [InlineData(false, 5)]
    [InlineData(false, 6)]
    [InlineData(false, 0)]
    public async Task NotificationKeepsOnlyTheMatchingSnapshot(bool stream, long revision)
    {
        var change = $$"""{"namespaceId":"public","group":"DEFAULT_GROUP","key":"config","revision":{{revision}},"deleted":{{(revision == 0 ? "true" : "false")}}}""";
        var online = true;
        using var http = new HttpClient(new RoutedHandler(path => !online ? null : path switch
        {
            "/api/v1/identity" => (Identity, "application/json"),
            "/api/v1/configs" => (Content, "application/json"),
            "/api/v1/configs/watch" => ($$"""{"changes":[{{change}}]}""", "application/json"),
            _ => ($"event: config\ndata: {change}\n\n", "text/event-stream")
        }));
        var api = new OrbitClient(http, Nodes, expectedClusterId: "alpha",
            snapshots: new(_directory.FullName, _key, TimeSpan.FromMinutes(1))).Configs;
        var fresh = await api.ReadAsync(Config);
        if (stream)
        {
            await using var iter = api.StreamAsync(Config).GetAsyncEnumerator();
            Assert.True(await iter.MoveNextAsync());
            Assert.Equal(revision, iter.Current.Revision);
        }
        else Assert.Equal(revision, Assert.Single(await api.WatchAsync([new(Config, 0)])).Revision);

        online = false;
        if (revision == fresh.Value.Revision)
        {
            var cached = await api.ReadAsync(Config);
            Assert.True(cached.IsStale);
            Assert.Equal(fresh.Value, cached.Value);
            Assert.Equal(fresh.CapturedAt, cached.CapturedAt);
        }
        else
        {
            Assert.Empty(_directory.GetFiles());
            await Assert.ThrowsAsync<OrbitException>(() => api.ReadAsync(Config));
        }
    }

    // 按路径返回正文和媒体类型，返回 null 表示服务端不可用。
    private sealed class RoutedHandler(Func<string, (string Body, string Type)?> route) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(route(request.RequestUri!.AbsolutePath) is not { } reply
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(reply.Body, Encoding.UTF8, reply.Type)
                });
    }

    /// <summary>服务发现按查询维度隔离，不能将其他可用区的实例当成本地实例。</summary>
    [Fact]
    public async Task DiscoveryScopeIncludesZone()
    {
        var handler = new RecordingHandler(i => i > 2 ? HttpStatusCode.BadGateway : HttpStatusCode.OK)
        {
            JsonBody = i => i == 2 ? """{"items":[]}""" : Identity
        };
        using var http = new HttpClient(handler);
        var api = new OrbitClient(http, Nodes, expectedClusterId: "alpha",
            snapshots: new(_directory.FullName, _key, TimeSpan.FromMinutes(1))).Services;
        await api.ReadAsync("orders", zones: ["east"]);
        Assert.True((await api.ReadAsync("orders", zones: ["east"])).IsStale);
        await Assert.ThrowsAsync<OrbitException>(() => api.ReadAsync("orders", zones: ["west"]));
    }

    /// <summary>模拟运行期目录被卸载。成功的实时读取仍可交付，后续断网不能回退到旧文件。</summary>
    [Fact]
    public async Task CacheWriteFailureDoesNotMaskNetworkSuccess()
    {
        var handler = new RecordingHandler(i => i > 2 ? HttpStatusCode.BadGateway : HttpStatusCode.OK)
        {
            JsonBody = i => i == 2 ? Content : Identity
        };
        using var http = new HttpClient(handler);
        var cache = Path.Combine(_directory.FullName, "cache");
        var api = new OrbitClient(http, Nodes, expectedClusterId: "alpha",
            snapshots: new(cache, _key, TimeSpan.FromMinutes(1))).Configs;
        Directory.Delete(cache);
        Assert.False((await api.ReadAsync(Config)).IsStale);
        await Assert.ThrowsAsync<OrbitException>(() => api.ReadAsync(Config));
    }
}
