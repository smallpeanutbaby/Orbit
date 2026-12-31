using System.Net;
using System.Text.Json;
using Orbit.Client;
using Orbit.Client.Services;
using Orbit.UnitTests.Support;

namespace Orbit.UnitTests.Client;

/// <summary>两个反向代理共用同一套范围校验、健康过滤与地址归并规则。</summary>
public sealed class OrbitServiceTargetTests
{
    private static readonly ServiceInstance East = new("shop", "core", "orders", "east", "127.0.0.1",
        8080, 1, true, true, false, new Dictionary<string, string>(), 0, "a");

    private static RecordingHandler Registry(params ServiceInstance[] items) =>
        new(_ => HttpStatusCode.OK) { JsonBody = _ => JsonSerializer.Serialize(new { items }, JsonSerializerOptions.Web) };

    /// <summary>过滤停用、权重为零和范围外的实例，跨区重复地址只出现一次。不健康的实例只在保护生效时返回，需要保留。</summary>
    [Fact]
    public async Task DeliversOnlyDistinctAvailableEndpoints()
    {
        var zones = new[] { "west", "east", "east" };
        var target = new OrbitServiceTarget("orders", "shop", "core", zones);
        zones[1] = "north";
        var handler = Registry(East, East with { Zone = "west", Ip = "::ffff:127.0.0.1" },
            East with { Zone = "north", Port = 9001 }, East with { Healthy = false, Port = 9002 },
            East with { Enabled = false, Port = 9003 }, East with { Weight = 0, Port = 9004 },
            East with { Ip = "::1", Port = 8443 });
        using var http = new HttpClient(handler);
        var result = await target.ResolveAsync(new OrbitClient(http, [new Uri("https://registry.local")]));
        Assert.Equal(new[] { "127.0.0.1:8080", "127.0.0.1:9002", "[::1]:8443" }, result.Select(endpoint => endpoint.ToString()));
        var query = Uri.UnescapeDataString(Assert.Single(handler.Calls).Uri.Query);
        Assert.Contains("zones=east,west", query);
        Assert.Contains("availableOnly=true", query);
        Assert.Contains("namespaceId=shop", query);
        Assert.Contains("group=core", query);
    }

    /// <summary>遇到无效地址或错误服务标识时拒绝整批结果，避免部分错误被缓存为有效快照。</summary>
    [Fact]
    public async Task RejectsWrongScopeAndInvalidEndpoints()
    {
        var target = new OrbitServiceTarget("orders", "shop", "core");
        foreach (var row in new[] { East with { NamespaceId = "other" }, East with { Service = "billing" },
                     East with { Group = "other" }, East with { Port = 0 }, East with { Port = 65536 },
                     East with { Ip = "127.1" }, East with { Ip = "https://host.invalid" } })
        {
            using var http = new HttpClient(Registry(East, row));
            var client = new OrbitClient(http, [new Uri("https://registry.local")]);
            await Assert.ThrowsAsync<InvalidDataException>(() => target.ResolveAsync(client));
        }
    }

    /// <summary>在构造网关时拒绝拼接的服务名，避免直到订阅建立时才收到无效请求响应。</summary>
    [Fact]
    public void RequiresSeparateServiceAndGroup() =>
        Assert.Throws<ArgumentException>(() => new OrbitServiceTarget("group@@orders"));

    /// <summary>显式传入无效名称时应直接报错，避免过滤条件意外扩大。</summary>
    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("east,west")]
    [InlineData("east ")]
    public void RejectsAmbiguousZones(string zone) =>
        Assert.Throws<ArgumentException>(() => new OrbitServiceTarget("orders", zones: [zone]));
}
