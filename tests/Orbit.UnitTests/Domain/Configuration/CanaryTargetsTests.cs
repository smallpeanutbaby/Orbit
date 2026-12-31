using System.Net;
using Orbit.Domain.Common;
using Orbit.Domain.Configuration;

namespace Orbit.UnitTests.Domain.Configuration;

/// <summary>检查指定客户端的命中规则、写法统一和输入校验。</summary>
public sealed class CanaryTargetsTests
{
    private static readonly ConfigKey Key = new("prod", "shop", "color");

    private static ConfigReader Reader(string? ip, string labels = "", string? id = "web-1") =>
        new(id, ip is null ? null : IPAddress.Parse(ip), ClientLabels.Parse(labels));

    private static bool Hit(CanaryTargets? targets, ConfigReader reader, int percentage = 0) =>
        new Canary(Key, 1, percentage, 7, targets).Matches(reader, 7);

    /// <summary>单个地址和网段都能命中，双栈监听时的映射地址按 IPv4 比较。</summary>
    [Fact]
    public void AddressesMatchHostsAndNetworks()
    {
        var targets = CanaryTargets.Create(["10.0.1.8", "10.0.3.0/24", "fd00::/8"], null);
        Assert.True(Hit(targets, Reader("10.0.1.8")));
        Assert.True(Hit(targets, Reader("::ffff:10.0.1.8")));
        Assert.True(Hit(targets, Reader("10.0.3.200")));
        Assert.True(Hit(targets, Reader("fd12::1")));
        Assert.False(Hit(targets, Reader("10.0.1.9")));
        Assert.False(Hit(targets, Reader(null)));
    }

    /// <summary>同名标签满足任一取值即可，不同名称须全部满足。标签和地址任一命中即可。</summary>
    [Fact]
    public void LabelsCombineAcrossNames()
    {
        var targets = CanaryTargets.Create(["10.0.1.8"], new Dictionary<string, string?[]?>
            { ["region"] = ["hz", "sh"], ["env"] = ["test"] });
        Assert.True(Hit(targets, Reader("172.16.0.1", "region=sh,env=test")));
        Assert.False(Hit(targets, Reader("172.16.0.1", "region=sh")));
        Assert.False(Hit(targets, Reader("172.16.0.1", "region=bj,env=test")));
        Assert.False(Hit(targets, Reader("172.16.0.1", "region=SH,env=test")));
        Assert.True(Hit(targets, Reader("10.0.1.8")));
    }

    /// <summary>只带标签的客户端可以命中标签，但没有标识就不参与百分比。两者都没有时只读正式版。</summary>
    [Fact]
    public void UndeclaredReadersStayOnStable()
    {
        var targets = CanaryTargets.Create(["10.0.1.8"], new Dictionary<string, string?[]?> { ["env"] = ["test"] });
        Assert.False(Hit(targets, Reader("10.0.1.8", id: null)));
        Assert.True(Hit(targets, Reader("10.0.9.9", "env=test", null)));
        Assert.False(Hit(targets, Reader("10.0.9.9", "env=prod", null), 99));
        Assert.False(Hit(null, Reader("10.0.9.9", "env=prod", null), 99));
        Assert.False(new Canary(Key, 1, 0, 6, targets).Matches(Reader("10.0.1.8"), 7));
    }

    /// <summary>不同写法得到同一规则，经数据库文本往返后不变。没有任何条件时返回空。</summary>
    [Fact]
    public void EquivalentRulesShareOneText()
    {
        var first = CanaryTargets.Create([" 10.0.1.8/32", "10.0.1.8"], new Dictionary<string, string?[]?>
            { ["地域"] = ["杭州", "上海", "杭州"] })!;
        var second = CanaryTargets.Create(["10.0.1.8"], new Dictionary<string, string?[]?> { ["地域"] = ["上海", "杭州"] })!;
        Assert.Equal(first, second);
        Assert.Equal(first.GetHashCode(), second.GetHashCode());
        Assert.Equal(["10.0.1.8"], first.Ips);
        Assert.Contains("杭州", first.ToString());
        Assert.Equal(first, CanaryTargets.Parse(first.ToString()));
        Assert.Null(CanaryTargets.Create([], new Dictionary<string, string?[]?>()));
        Assert.Null(CanaryTargets.Parse(null));
    }

    /// <summary>地址写错、网段含主机位、标签缺值或数量过多时拒绝保存。</summary>
    [Fact]
    public void InvalidTargetsAreRejected()
    {
        foreach (var ip in new[] { "", "10", "010.0.0.1", "10.0.0.1/24", "10.0.0.0/33", "web-1", null })
            Assert.Throws<Fault>(() => CanaryTargets.Create([ip], null));
        foreach (var values in new string?[]?[] { null, [], [null], ["a,b"], ["a=b"], [new string('x', 65)] })
            Assert.Throws<Fault>(() => CanaryTargets.Create(null, new Dictionary<string, string?[]?> { ["env"] = values }));
        Assert.Throws<Fault>(() => CanaryTargets.Create([.. Enumerable.Range(0, 101).Select(i => $"10.0.0.{i}")], null));
        foreach (var labels in new[] { "env", "=x", "env=", "env=a,env=b", "a=1,", string.Join(',', Enumerable.Range(0, 17).Select(i => $"k{i}=v")) })
            Assert.Throws<Fault>(() => ClientLabels.Parse(labels));
        Assert.Equal(0, ClientLabels.Parse("").Count);
    }
}
