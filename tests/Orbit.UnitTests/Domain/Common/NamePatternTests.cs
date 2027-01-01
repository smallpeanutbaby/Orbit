using Orbit.Domain.Common;

namespace Orbit.UnitTests.Domain.Common;

/// <summary>验证名称模式的匹配范围。匹配结果决定订阅者会收到哪些变更。</summary>
public sealed class NamePatternTests
{
    /// <summary>星号匹配任意长度的内容，其余字符须完全相同。</summary>
    [Theory]
    [InlineData("*", "orders", true)]
    [InlineData("order-*", "order-api", true)]
    [InlineData("order-*", "order-", true)]
    [InlineData("order-*", "order", false)]
    [InlineData("order-*", "Order-api", false)]
    [InlineData("*-api", "order-api", true)]
    [InlineData("*-api", "order-api-v2", false)]
    [InlineData("app-*.json", "app-db.json", true)]
    [InlineData("app-*.json", "app-.json", true)]
    [InlineData("app-*.json", "app-db.yaml", false)]
    [InlineData("a*b*c", "a1b2c", true)]
    [InlineData("a*b*c", "abc", true)]
    [InlineData("a*b*c", "acb", false)]
    [InlineData("a*bc*c", "abcc", true)]
    [InlineData("a*bc*c", "abc", false)]
    [InlineData("ab*ba", "aba", false)]
    [InlineData("**", "x", true)]
    [InlineData("a*%*", "a_%", true)]
    [InlineData("订单*", "订单服务", true)]
    public void MatchesWholeName(string pattern, string name, bool expected) =>
        Assert.Equal(expected, NamePattern.Parse(pattern).Matches(name));

    /// <summary>没有星号的名称应直接订阅。固定前缀用于缩小数据库读取范围。</summary>
    [Fact]
    public void RequiresAnAsteriskAndExposesTheFixedPrefix()
    {
        Assert.Equal(ErrorCode.InvalidRequest, Assert.Throws<Fault>(() => NamePattern.Parse("orders")).Code);
        Assert.Equal("app-", NamePattern.Parse("app-*-x*").Prefix);
        Assert.Equal("", NamePattern.Parse("*.json").Prefix);
    }
}
