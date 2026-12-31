using Orbit.Domain.Configuration;

namespace Orbit.UnitTests.Domain.Configuration;

/// <summary>检查正文搜索给出的行号和片段。</summary>
public sealed class ConfigMatchTests
{
    [Theory]
    [InlineData("a: 1\r\n  timeout: 30\r\nb: 2", "timeout", 2, "timeout: 30")]
    [InlineData("timeout", "timeout", 1, "timeout")]
    [InlineData("\n\n库存: 上海\n", "上海", 3, "库存: 上海")]
    public void ReportsTheFirstMatchingLine(string content, string text, int line, string expected) =>
        Assert.Equal(new ConfigMatch(line, expected), ConfigMatch.Find(content, text));

    [Fact]
    public void IsCaseSensitive() => Assert.Null(ConfigMatch.Find("Timeout: 30", "timeout"));

    /// <summary>很长的一行只截取匹配附近的内容，开头和结尾用省略号标明。</summary>
    [Theory]
    [InlineData(0, false, true)]
    [InlineData(5000, true, true)]
    [InlineData(9995, true, false)]
    public void ShortensLongLinesAroundTheMatch(int at, bool cutBefore, bool cutAfter)
    {
        var line = new string('x', 10_000).Remove(at, 5).Insert(at, "MATCH");
        var found = ConfigMatch.Find("first\n" + line, "MATCH")!;
        Assert.Equal(2, found.Line);
        Assert.Contains("MATCH", found.Text);
        Assert.InRange(found.Text.Length, 160, 162);
        Assert.Equal((cutBefore, cutAfter), (found.Text.StartsWith('…'), found.Text.EndsWith('…')));
    }

    /// <summary>截断位置落在表情中间时整体舍去，不产生无法编码的半个字符。</summary>
    [Fact]
    public void NeverSplitsSurrogatePairs()
    {
        for (var shift = 0; shift < 2; shift++)
        {
            var emoji = string.Concat(Enumerable.Repeat("😀", 200));
            var found = ConfigMatch.Find(new string('a', shift) + emoji + "key" + emoji, "key")!;
            Assert.DoesNotContain('\uFFFD', System.Text.Encoding.UTF8.GetString(System.Text.Encoding.UTF8.GetBytes(found.Text)));
            Assert.Contains("key", found.Text);
        }
    }
}
