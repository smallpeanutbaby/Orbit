using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using Orbit.Client;
using Orbit.Client.Services;
using Orbit.Client.Snapshots;
using Orbit.UnitTests.Support;

namespace Orbit.UnitTests.Client;

/// <summary>验证按权重选择、热更新、故障避让，以及注册中心断线和撤销授权时的不同处理。</summary>
public sealed class ServiceSelectorTests : IDisposable
{
    private readonly ServiceServer _server = new();
    private readonly HttpClient _http;
    private readonly CancellationTokenSource _limit = new(TimeSpan.FromSeconds(15));
    private readonly OrbitServiceTarget _orders = new("orders");

    public ServiceSelectorTests() => _http = new(_server);

    public void Dispose()
    {
        _http.Dispose();
        _limit.Dispose();
    }

    private OrbitClient Connect(SnapshotOptions? snapshots = null, bool protect = false) =>
        new(_http, [new Uri("http://orbit.local")], expectedClusterId: "test", snapshots: snapshots) { EmptyProtection = protect };

    /// <summary>开启推空保护后，列表突然变空仍使用最后一份，恢复后立即使用新列表。撤销授权不受保护，直接查询返回真实结果。</summary>
    [Fact]
    public async Task KeepsTheLastListWhenItSuddenlyBecomesEmpty()
    {
        _server.Publish(("10.0.0.1", 1), ("10.0.0.2", 1));
        var client = Connect(protect: true);
        var published = new ConcurrentQueue<int>();
        var reports = new ConcurrentQueue<Exception>();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_limit.Token);
        var tracking = _orders.TrackAsync(client, items => published.Enqueue(items.Count), reports.Enqueue, TimeSpan.Zero, stop.Token);
        await Until(() => Task.FromResult(published.Count == 1));

        _server.Publish();
        await Until(() => Task.FromResult(!reports.IsEmpty));
        _server.Publish();
        Assert.Empty(await client.Services.DiscoverAsync("orders", ct: _limit.Token));
        _server.Publish(("10.0.0.3", 1));
        await Until(() => Task.FromResult(published.LastOrDefault() == 1));
        Assert.IsType<EmptyListException>(Assert.Single(reports));
        Assert.DoesNotContain(0, published);

        // 断线后恢复的第一份列表为空，同样保留。
        _server.Disconnect();
        _server.Publish();
        _server.Reconnect();
        await Until(() => Task.FromResult(reports.OfType<EmptyListException>().Count() == 2));
        Assert.DoesNotContain(0, published);

        _server.Deny();
        await Until(() => Task.FromResult(published.LastOrDefault() == 0));
        await stop.CancelAsync();
        await tracking;
    }

    private async Task<Dictionary<string, int>> Count(ServiceSelector selector, int times)
    {
        var hits = new Dictionary<string, int>();
        for (var i = 0; i < times; i++)
        {
            var ip = (await selector.SelectAsync(_limit.Token)).Address.Address.ToString();
            hits[ip] = hits.GetValueOrDefault(ip) + 1;
        }
        return hits;
    }

    // 推送异步到达。持续选择，直到结果符合预期。
    private async Task Until(Func<Task<bool>> reached)
    {
        while (!await reached()) await Task.Delay(10, _limit.Token);
    }

    /// <summary>流量比例跟随权重。修改权重后无需重建选择器，并发请求只占一条订阅。</summary>
    [Fact]
    public async Task FollowsWeightsOverOneSubscription()
    {
        _server.Publish(("10.0.0.1", 9), ("10.0.0.2", 1));
        using var selector = new ServiceSelector(Connect(), _orders);
        Assert.Empty(_server.Calls);
        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => selector.SelectAsync(_limit.Token).AsTask()));
        // 期望 2000 次，标准差约 42，区间留有 10 倍以上余量。
        Assert.InRange((await Count(selector, 20_000))["10.0.0.2"], 1_500, 2_500);

        _server.Publish(("10.0.0.1", 1), ("10.0.0.2", 9));
        await Until(async () => (await Count(selector, 200)).GetValueOrDefault("10.0.0.2") > 130);
        Assert.InRange((await Count(selector, 20_000))["10.0.0.1"], 1_500, 2_500);
        Assert.Equal(1, _server.Streams);
    }

    /// <summary>注册中心断线不影响服务间调用。恢复后使用新列表，撤销授权时立即清空。</summary>
    [Fact]
    public async Task KeepsLastInstancesWhileDisconnectedButClearsOnDenial()
    {
        _server.Publish(("10.0.0.1", 1));
        using var selector = new ServiceSelector(Connect(), _orders);
        await selector.SelectAsync(_limit.Token);
        var before = _server.Calls.Count;
        _server.Disconnect();
        await Until(() => Task.FromResult(_server.Calls.Count > before));
        Assert.Equal("10.0.0.1:8080", (await selector.SelectAsync(_limit.Token)).Address.ToString());

        _server.Publish(("10.0.0.2", 1));
        _server.Reconnect();
        await Until(async () => (await selector.SelectAsync(_limit.Token)).Address.ToString() == "10.0.0.2:8080");

        _server.Deny();
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => Until(async () =>
        {
            await selector.SelectAsync(_limit.Token);
            return false;
        }));
        Assert.Equal(HttpStatusCode.Forbidden, Assert.IsType<OrbitException>(error.InnerException).StatusCode);
    }

    /// <summary>注册中心停机后，租约过期会使首份列表缺少仍在运行的实例。宽限期内保留它们，重新出现后注销立即生效。</summary>
    [Fact]
    public async Task RetainsUnregisteredInstancesBrieflyAfterReconnect()
    {
        var lists = new ConcurrentQueue<string>();
        var errors = new ConcurrentQueue<Exception>();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_limit.Token);
        _server.Publish(("10.0.0.1", 1), ("10.0.0.2", 1), ("10.0.0.3", 1));
        var tracking = _orders.TrackAsync(Connect(), list => lists.Enqueue(string.Join(' ', list
            .Select(item => item.Address.Address.ToString()[^1]).Order())), errors.Enqueue, TimeSpan.FromSeconds(2), stop.Token);
        await Until(() => Task.FromResult(lists.Contains("1 2 3")));
        _server.Disconnect();
        await Until(() => Task.FromResult(!errors.IsEmpty));
        Assert.Single(lists);

        // 恢复时只有实例 1 完成注册，随后实例 2 重新注册又正常注销，实例 3 一直没有回来。
        _server.Publish(("10.0.0.1", 1));
        _server.Reconnect();
        await Until(() => Task.FromResult(lists.Count == 2));
        _server.Publish(("10.0.0.1", 1), ("10.0.0.2", 1));
        await Until(() => Task.FromResult(lists.Count == 3));
        _server.Publish(("10.0.0.1", 1));
        await Until(() => Task.FromResult(lists.Count == 5));
        Assert.Equal(new[] { "1 2 3", "1 2 3", "1 2 3", "1 3", "1" }, lists);

        _server.Deny();
        await Until(() => Task.FromResult(lists.Last() == ""));
        await stop.CancelAsync();
        await tracking;
        Assert.Throws<ArgumentOutOfRangeException>(() =>
        {
            _ = _orders.TrackAsync(Connect(), _ => { }, reconnectGrace: TimeSpan.FromSeconds(-1));
        });
    }

    /// <summary>从未取得列表时立即报告原因，不让请求一直等待。注册中心恢复后自动可用，空列表给出明确错误。</summary>
    [Fact]
    public async Task FailsFastUntilRegistryIsReachable()
    {
        _server.Disconnect();
        using var selector = new ServiceSelector(Connect(), _orders);
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => selector.SelectAsync(_limit.Token).AsTask());
        Assert.Contains("无法从 Orbit 读取服务 orders", error.Message);
        Assert.NotNull(error.InnerException);

        _server.Publish(("10.0.0.1", 1));
        _server.Reconnect();
        await Until(async () =>
        {
            try { return (await selector.SelectAsync(_limit.Token)).Weight == 1; }
            catch (HttpRequestException) { return false; }
        });
        _server.Publish();
        error = await Assert.ThrowsAsync<HttpRequestException>(() => Until(async () =>
        {
            await selector.SelectAsync(_limit.Token);
            return false;
        }));
        Assert.Contains("服务 orders 没有可用实例", error.Message);
    }

    /// <summary>启用离线快照后，应用在注册中心不可用时重启也能找到上次的实例。</summary>
    [Fact]
    public async Task StartsFromSnapshotWhileOffline()
    {
        var directory = Directory.CreateTempSubdirectory("orbit-selector-");
        try
        {
            var options = new SnapshotOptions(directory.FullName, RandomNumberGenerator.GetBytes(32), TimeSpan.FromMinutes(5));
            _server.Publish(("10.0.0.1", 3));
            using (var first = new ServiceSelector(Connect(options), _orders)) await first.SelectAsync(_limit.Token);
            _server.Disconnect();
            using var restarted = new ServiceSelector(Connect(options), _orders);
            Assert.Equal(3, (await restarted.SelectAsync(_limit.Token)).Weight);
        }
        finally { directory.Delete(true); }
    }

    /// <summary>故障实例在冷却期内让出流量，到期后恢复。全部故障时仍然尝试，不会自行中断服务。</summary>
    [Fact]
    public async Task AvoidsFailedInstancesDuringCooldown()
    {
        _server.Publish(("10.0.0.1", 1), ("10.0.0.2", 1));
        using var selector = new ServiceSelector(Connect(), _orders, TimeSpan.FromMilliseconds(400));
        var failed = await selector.SelectAsync(_limit.Token);
        selector.ReportFailure(failed);
        Assert.False((await Count(selector, 100)).ContainsKey(failed.Address.Address.ToString()));
        await Until(async () => (await Count(selector, 50)).Count == 2);

        var endpoints = new HashSet<ServiceEndpoint>();
        while (endpoints.Count < 2) endpoints.Add(await selector.SelectAsync(_limit.Token));
        foreach (var endpoint in endpoints) selector.ReportFailure(endpoint);
        Assert.Contains(await selector.SelectAsync(_limit.Token), endpoints);
    }

    /// <summary>释放后停止选择，正在等待首次列表的调用也会结束。</summary>
    [Fact]
    public async Task StopsAfterDispose()
    {
        _server.Publish(("10.0.0.1", 1));
        var selector = new ServiceSelector(Connect(), _orders);
        await selector.SelectAsync(_limit.Token);
        selector.Dispose();
        selector.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => selector.SelectAsync(_limit.Token).AsTask());
        Assert.Throws<ArgumentOutOfRangeException>(() => new ServiceSelector(Connect(), _orders, TimeSpan.FromSeconds(-1)));
        Assert.Throws<ArgumentException>(() => WeightedRandom.Pick(Array.Empty<int>(), _ => 1));
    }
}
