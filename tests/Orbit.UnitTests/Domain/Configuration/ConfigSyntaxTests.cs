using Orbit.Domain.Common;
using Orbit.Domain.Configuration;

namespace Orbit.UnitTests.Domain.Configuration;

/// <summary>校验结构化配置，解析错误不得把源文档片段交给调用方。</summary>
public sealed class ConfigSyntaxTests
{
    private static readonly ConfigKey Key = new("public", "orders", "app");

    /// <summary>不接受重复 JSON 属性、未闭合的 YAML 集合、XML 外部声明及无效 Unicode 转义。</summary>
    [Theory]
    [InlineData("json", "{\"password\":")]
    [InlineData("json", "{\"password\":1,\"password\":2}")]
    [InlineData("yaml", "password: [a, b")]
    [InlineData("xml", "<password>")]
    [InlineData("xml", "<!DOCTYPE password><password/>")]
    [InlineData("properties", "password=\\u2xyz")]
    public void ParseFailuresUseSafeMessages(string format, string content)
    {
        var invalid = new Change(Key, format, content, 0);
        var error = Assert.Throws<Fault>(() => invalid.ShouldApply(null));
        Assert.Equal(Failure.Invalid, error.Kind);
        Assert.DoesNotContain("password", error.Message);
    }

    /// <summary>解析库对部分错误只抛通用异常，或报告超出正文的行号。每种情况都须返回正文内的行号。</summary>
    [Theory]
    [InlineData("a: 1\nb: [1, 2\nc: 3\n", 3)]
    [InlineData("a: 1\r\nb: {x: 1\r\nc: 3\r\n", 3)]
    [InlineData("a: 1\nb: [1, 2", 2)]
    [InlineData("a: 1\nb: !!] x\nc: 3\n", 2)]
    [InlineData("a: 1\nb: c: d\ne: 3\n", 2)]
    public void YamlFailuresPointToALineInTheDocument(string content, int line)
    {
        var error = Assert.Throws<Fault>(() => new Change(Key, "yaml", content, 0).ShouldApply(null));
        Assert.Equal(ErrorCode.ConfigContentInvalid, error.Code);
        Assert.Equal($"YAML 格式错误，行 {line}。", error.Message);
    }

    /// <summary>别名只能引用同一文档中前文的锚点。先引用后定义的写法会让部分解析库无限递归。</summary>
    [Theory]
    [InlineData("a: 1\nb: *password\n", 2)]
    [InlineData("*password : 1\nx: &password\n  y: 2\n", 1)]
    [InlineData("x: &password 1\n---\ny: *password\n", 3)]
    public void YamlAliasesNeedAnEarlierAnchor(string content, int line)
    {
        var error = Assert.Throws<Fault>(() => new Change(Key, "yaml", content, 0).ShouldApply(null));
        Assert.Equal(ErrorCode.ConfigContentInvalid, error.Code);
        Assert.Equal($"YAML 引用了未定义的锚点，行 {line}。", error.Message);
    }

    /// <summary>应用逐层展开正文，三种格式的层数上限相同，避免一份配置让所有读取它的应用退出。</summary>
    [Theory]
    [InlineData("json", "[", "]")]
    [InlineData("yaml", "[", "]")]
    [InlineData("xml", "<a>", "</a>")]
    public void NestingStopsAtTheSameDepth(string format, string open, string close)
    {
        string Nest(int depth) => string.Concat(Enumerable.Repeat(open, depth)) + string.Concat(Enumerable.Repeat(close, depth));
        Assert.True(new Change(Key, format, Nest(64), 0).ShouldApply(null));
        var error = Assert.Throws<Fault>(() => new Change(Key, format, Nest(65), 0).ShouldApply(null));
        Assert.Equal(ErrorCode.ConfigContentInvalid, error.Code);
    }

    /// <summary>通过校验后写入原始字符串，避免解析器重排键、换行或转义。</summary>
    [Theory]
    [InlineData("json", "{ \"lang\": \"中文\" }\r\n")]
    [InlineData("yaml", "services:\n  - registry\n  - console\n")]
    [InlineData("yaml", "base: &base { x: 1 }\nweb:\n  <<: *base\nname: &n web\n*n : 2\n")]
    [InlineData("xml", "<configuration enabled='true'/>")]
    [InlineData("properties", "# note\nkey=\\u4e00")]
    [InlineData("properties", "path=\\\\users\\\\alice")]
    [InlineData("html", "<div>fragment</div>")]
    public void ValidDocumentsKeepOriginalText(string format, string content)
    {
        var change = new Change(Key, format, content, 0);
        Assert.True(change.ShouldApply(null));
        Assert.Equal(content, change.Content);
    }
}
