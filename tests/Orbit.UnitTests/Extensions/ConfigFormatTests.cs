using Microsoft.Extensions.Configuration;
using Orbit.Client;
using Orbit.Extensions;
using Orbit.UnitTests.Support;

namespace Orbit.UnitTests.Extensions;

/// <summary>通过公开的配置入口验证各种正文格式的展开规则。</summary>
public sealed class ConfigFormatTests
{
    private static IConfigurationRoot Read(string format, string content, string? section = null)
    {
        var server = new ConfigServer();
        server.Set(format, content, 1);
        var client = new OrbitClient(new HttpClient(server), [new Uri("http://orbit.local")]);
        return new ConfigurationBuilder().AddOrbit(client, new("orders"), section: section).Build();
    }

    /// <summary>三种结构化格式表达相同的层级时，应用读到相同的键和值。</summary>
    [Theory]
    [InlineData("json", """{"Db":{"Host":"a","Ports":[1,2]},"On":true}""")]
    [InlineData("yaml", "Db:\n  Host: a\n  Ports: [1, 2]\nOn: true\n")]
    [InlineData("xml", "<any><Db><Host>a</Host><Ports>1</Ports><Ports>2</Ports></Db><On>true</On></any>")]
    [InlineData("properties", "Db.Host=a\nDb.Ports.0: 1\nDb.Ports.1 2\nOn = true")]
    public void ExpandsTheSameHierarchy(string format, string content)
    {
        using var config = (ConfigurationRoot)Read(format, content);
        Assert.Equal("a", config["db:host"]);
        Assert.Equal("1", config["Db:Ports:0"]);
        Assert.Equal("2", config["Db:Ports:1"]);
        // 官方 JSON 配置源把布尔值写作 True，绑定时不区分大小写。
        Assert.Equal("true", config["On"], ignoreCase: true);
    }

    /// <summary>文本配置没有内部结构，以配置键名读取整段内容。</summary>
    [Theory]
    [InlineData("text")]
    [InlineData("html")]
    public void ExposesPlainTextUnderItsKey(string format)
    {
        using var config = (ConfigurationRoot)Read(format, "a=1\nb: 2");
        Assert.Equal("a=1\nb: 2", config["orders"]);
    }

    /// <summary>指定配置节后，不会污染根级的同名键。</summary>
    [Fact]
    public void PlacesKeysUnderSection()
    {
        using var config = (ConfigurationRoot)Read("json", """{"PageSize":20}""", "Orders:Web");
        Assert.Equal("20", config["Orders:Web:PageSize"]);
        Assert.Null(config["PageSize"]);
    }

    /// <summary>合并键的优先级和空值写法遵循 YAML 约定。</summary>
    [Fact]
    public void ResolvesYamlMergesAndNulls()
    {
        using var config = (ConfigurationRoot)Read("yaml", """
            base: &base { host: a, port: 1 }
            other: &other { port: 9, tls: on }
            web:
              port: 2
              <<: [*base, *other]
            copy: *base
            none: ~
            quoted: "null"
            empty: []
            """);
        Assert.Equal("a", config["web:host"]);
        Assert.Equal("2", config["web:port"]);
        Assert.Equal("on", config["web:tls"]);
        Assert.Equal("1", config["copy:port"]);
        Assert.Null(config["none"]);
        Assert.Equal("null", config["quoted"]);
        Assert.Equal("", config["empty"]);
    }

    /// <summary>覆盖 Properties 的注释、续行、转义和重复键规则。</summary>
    [Fact]
    public void FollowsPropertiesEscapes()
    {
        using var config = (ConfigurationRoot)Read("properties", """
            # 注释
              ! 也是注释
            Logging.LogLevel.Microsoft\.AspNetCore = Warning
            url=http://host:80/a.b?c=d
            list=a,\
                 b
            path=C\:\\temp\\
            name=\u8ba2\u5355
            flag
            twice=1
            twice=2
            """);
        Assert.Equal("Warning", config["Logging:LogLevel:Microsoft.AspNetCore"]);
        Assert.Equal("http://host:80/a.b?c=d", config["url"]);
        Assert.Equal("a,b", config["list"]);
        Assert.Equal("""C:\temp\""", config["path"]);
        Assert.Equal("订单", config["name"]);
        Assert.Equal("", config["flag"]);
        Assert.Equal("2", config["twice"]);
    }

    /// <summary>无法展开的正文终止启动，异常不泄露内容。循环引用和别名膨胀也须及时停止。</summary>
    [Theory]
    [InlineData("json", """["secret-7"]""")]
    [InlineData("json", """{"secret-7":1,"SECRET-7":2}""")]
    [InlineData("yaml", "- secret-7")]
    [InlineData("yaml", "a: secret-7\nA: 2")]
    [InlineData("yaml", "a: 1\n---\nb: secret-7")]
    [InlineData("yaml", "a: &a\n  secret-7: *a")]
    [InlineData("yaml", "a: *secret-7")]
    [InlineData("yaml", "*b : secret-7\nx: &b\n  y: 2")]
    [InlineData("yaml", "x: &b 1\n---\n*b : secret-7")]
    [InlineData("yaml", "x: &b [secret-7]\n*b : 1")]
    [InlineData("yaml", "x: { [secret-7]: 1 }")]
    [InlineData("yaml", "a: &a [secret-7,x,x,x,x,x,x,x,x,x]\nb: &b [*a,*a,*a,*a,*a,*a,*a,*a,*a,*a]\n" +
        "c: &c [*b,*b,*b,*b,*b,*b,*b,*b,*b,*b]\nd: &d [*c,*c,*c,*c,*c,*c,*c,*c,*c,*c]\n" +
        "e: &e [*d,*d,*d,*d,*d,*d,*d,*d,*d,*d]\nf: &f [*e,*e,*e,*e,*e,*e,*e,*e,*e,*e]")]
    [InlineData("xml", "<a><b>secret-7</a>")]
    [InlineData("properties", "=secret-7")]
    public void RejectsContentWithoutLeakingIt(string format, string content)
    {
        var error = Assert.Throws<InvalidOperationException>(() => Read(format, content));
        Assert.IsType<FormatException>(error.InnerException);
        Assert.DoesNotContain("secret-7", error.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>旧版服务端可能已经保存了层数过多的 XML。应用须报告错误，不能因栈溢出退出。</summary>
    [Fact]
    public void RejectsDeepXmlWithoutCrashing()
    {
        string Nest(int depth) => string.Concat(Enumerable.Repeat("<a>", depth)) + "x" + string.Concat(Enumerable.Repeat("</a>", depth));
        Assert.Equal("x", ((ConfigurationRoot)Read("xml", Nest(64)))[string.Join(':', Enumerable.Repeat("a", 63))]);
        var error = Assert.Throws<InvalidOperationException>(() => Read("xml", Nest(36_000)));
        Assert.IsType<FormatException>(error.InnerException);
    }

    /// <summary>集合别名用作键时，解析库的比较次数随层数成倍增长。须在加载前拒绝，不能让应用卡住。</summary>
    [Fact]
    public void RejectsNestedAliasKeysImmediately()
    {
        var levels = Enumerable.Range(1, 60).Select(i => $"k{i}: &k{i} [*k{i - 1}, *k{i - 1}]\n");
        var content = "k0: &k0 [1]\n" + string.Concat(levels) + "? *k60\n: 1\n";
        Assert.Throws<InvalidOperationException>(() => Read("yaml", content));
    }

    /// <summary>引用标量的别名仍可用作键，值可以引用任意前文锚点。</summary>
    [Fact]
    public void AcceptsScalarAliasesAsYamlKeys()
    {
        using var config = (ConfigurationRoot)Read("yaml", "name: &n web\nlist: &l [a, { b: c }]\n*n : { ports: *l, *n : 3 }\n");
        Assert.Equal("a", config["web:ports:0"]);
        Assert.Equal("c", config["web:ports:1:b"]);
        Assert.Equal("3", config["web:web"]);
    }
}
