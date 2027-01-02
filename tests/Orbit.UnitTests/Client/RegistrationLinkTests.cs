using System.Net;
using Orbit.Client;
using Orbit.Client.Services;
using Orbit.UnitTests.Support;

namespace Orbit.UnitTests.Client;

/// <summary>代表实例的连接只用来更快发现进程退出，它的任何故障都不能影响续约和注册。</summary>
public sealed class RegistrationLinkTests : IDisposable
{
    private static readonly InstanceKey Key = new("orders", "127.0.0.1", 8080);
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);
    private readonly LeaseServer _server = new();
    private readonly HttpClient _http;
    private readonly ServiceClient _services;

    public RegistrationLinkTests()
    {
        _http = new(_server);
        _services = new OrbitClient(_http, [new("https://one.local")]).Services;
    }

    public void Dispose() => _http.Dispose();

    /// <summary>默认不建立连接。连接由托管代码维护，单次注册不能使用。</summary>
    [Fact]
    public async Task StaysOffByDefault()
    {
        await using (var lease = await _services.MaintainAsync(Key))
        {
            await Task.Delay(50);
            Assert.False(lease.IsConnected);
        }
        Assert.Equal(["register", "renew", "remove"], _server.Calls);
        await Assert.ThrowsAsync<ArgumentException>(() => _services.RegisterAsync(Key, new() { RemoveOnDisconnect = true }));
    }

    /// <summary>断开后先续约再用相同代次重连。正常退出时关闭连接并注销。</summary>
    [Fact]
    public async Task ReconnectsAfterRenewing()
    {
        var lease = await Start();
        var connect = "connect " + _server.Generation;
        _server.Disconnect();
        await _server.Until(connect, 2);
        await LeaseServer.Until(() => lease.IsConnected);
        Assert.Equal(["register", "connect", "connect", "remove"], Steps(await Stop(lease)));
        Assert.Equal(2, _server.Calls.Count(call => call == "renew"));
        Assert.Null(lease.ConnectionError);
    }

    /// <summary>节点请客户端改连时进程显然还在运行，不需要额外续约。</summary>
    [Fact]
    public async Task FollowsTheNodeThatMovesConnections()
    {
        var lease = await Start();
        _server.Move();
        await _server.Until("connect " + _server.Generation, 2);
        await Stop(lease);
        Assert.Equal(1, _server.Calls.Count(call => call == "renew"));
    }

    /// <summary>实例被移除后重新注册，立即换用新的代次连接，旧连接随之关闭。</summary>
    [Fact]
    public async Task UsesTheNewGeneration()
    {
        var lease = await Start();
        var first = _server.Generation;
        _server.Expire();
        _server.Disconnect();
        await _server.Until("register", 2);
        var second = _server.Generation;
        await _server.Until("connect " + second);
        await LeaseServer.Until(() => _server.Open == 1);
        Assert.NotEqual(first, second);
        await Stop(lease);
    }

    /// <summary>服务端不支持、拒绝或暂时没有这个实例时，注册照常有效，只记录原因。</summary>
    [Theory]
    [InlineData(HttpStatusCode.NotFound, "")]
    [InlineData(HttpStatusCode.Forbidden, "permission_denied")]
    [InlineData(HttpStatusCode.Conflict, "instance_changed")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "storage_unavailable")]
    public async Task KeepsTheRegistrationWhenTheConnectionIsRefused(HttpStatusCode status, string code)
    {
        _server.Refusal = (status, code);
        var lease = await _services.MaintainAsync(Key, new() { RemoveOnDisconnect = true });
        await LeaseServer.Until(() => lease.ConnectionError is not null);
        Assert.Equal(status, Assert.IsType<OrbitException>(lease.ConnectionError).StatusCode);
        Assert.False(lease.IsConnected);
        Assert.False(lease.Completion.IsCompleted);
        Assert.Equal("remove", (await Stop(lease)).Last());
    }

    /// <summary>地址改由其他进程使用后续约停止，连接也要关闭，否则注册中心会误以为进程还在。</summary>
    [Fact]
    public async Task ClosesWhenTheRegistrationEnds()
    {
        var lease = await Start();
        _server.Taken = true;
        _server.Disconnect();
        await Assert.ThrowsAsync<OrbitException>(() => lease.Completion.WaitAsync(Limit));
        await LeaseServer.Until(() => _server.Open == 0 && !lease.IsConnected);
        var calls = _server.Calls.Count;
        await Task.Delay(700);
        Assert.Equal((0, calls), (_server.Open, _server.Calls.Count));
    }

    private async Task<ServiceRegistration> Start()
    {
        var lease = await _services.MaintainAsync(Key, new() { RemoveOnDisconnect = true });
        await LeaseServer.Until(() => lease.IsConnected);
        await _server.Until("renew");
        return lease;
    }

    private async Task<string[]> Stop(ServiceRegistration lease)
    {
        await lease.DisposeAsync().AsTask().WaitAsync(Limit);
        await LeaseServer.Until(() => _server.Open == 0);
        Assert.False(lease.IsConnected);
        return [.. _server.Calls];
    }

    private static IEnumerable<string> Steps(IEnumerable<string> calls) =>
        calls.Select(call => call.Split(' ')[0]).Where(call => call != "renew");
}
