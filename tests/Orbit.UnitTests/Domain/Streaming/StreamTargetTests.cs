using Orbit.Application.Streaming;
using Orbit.Domain.Common;
using Orbit.Domain.Configuration;
using Orbit.Domain.Streaming;

namespace Orbit.UnitTests.Domain.Streaming;

/// <summary>服务和配置的目录身份、应用编码与灰度分桶按不同维度判断。</summary>
public sealed class StreamTargetTests
{
    /// <summary>同名服务与配置不能在批量监听或读取任务中合并。</summary>
    [Fact]
    public void DistinctKinds()
    {
        var config = StreamTarget.Config(new("public", "team", "orders"));
        var service = StreamTarget.Service(new("public", "team", "orders"));
        Assert.NotEqual(config, service);
    }

    /// <summary>应用编码遵循应用中心规则。应用和客户端名称均可省略。</summary>
    [Theory]
    [InlineData("Sales", null)]
    [InlineData("prod/ops", null)]
    [InlineData("sales", "client\n1")]
    [InlineData("sales", "")]
    public void RejectsInvalidIdentity(string? app, string? client)
    {
        Assert.Throws<Fault>(() => new StreamClient(app, client));
        Assert.Null(new StreamClient(null, null).AppId);
    }

    /// <summary>共享读结果按各客户端的标识选择生效版本，稳定基线变更后旧灰度失效。</summary>
    [Fact]
    public void SeparatesCanaryFromStable()
    {
        var canary = new Canary(new("public", "team", "orders"), 13, 100, 42);
        var snapshot = new StreamSnapshot([], 42, CanarySet.Of([canary]));
        Assert.Equal(42, snapshot.ForReader(ConfigReader.Anonymous));
        Assert.Equal(canary.Revision, snapshot.ForReader(new("web-01", null, ClientLabels.None)));
        Assert.Equal(43, (snapshot with { Revision = 43 }).ForReader(new("web-01", null, ClientLabels.None)));
    }
}
