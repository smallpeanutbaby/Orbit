using System.Net;
using System.Security.Cryptography;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Primitives;
using Orbit.Client;
using Orbit.Client.Snapshots;
using Orbit.Extensions;
using Orbit.UnitTests.Support;

namespace Orbit.UnitTests.Extensions;

/// <summary>验证启动、推送、删除、错误正文和断网时应用看到的配置。</summary>
public sealed class ConfigReloadTests
{
    private readonly ConfigServer _server = new();
    private readonly LogRecorder _log = new();

    private ConfigurationRoot Build(bool optional = false, SnapshotOptions? snapshots = null)
    {
        var client = new OrbitClient(new HttpClient(_server, disposeHandler: false), [new Uri("http://orbit.local")],
            "web", "token-1", snapshots is null ? null : "test", snapshots, clientId: "web-1");
        return (ConfigurationRoot)new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Size"] = "local" })
            .AddOrbit(client, new("orders"), optional, logger: _log).Build();
    }

    private static async Task Until(Func<bool> check)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (!check()) await Task.Delay(10, limit.Token);
    }

    /// <summary>推送后触发变更通知。灰度撤销时修订号变小，也要应用。</summary>
    [Fact]
    public async Task AppliesPushedRevisions()
    {
        _server.Set("json", """{"Size":1}""", 5);
        using var config = Build();
        Assert.Equal("1", config["Size"]);
        var reloads = 0;
        using var watch = ChangeToken.OnChange(config.GetReloadToken, () => Interlocked.Increment(ref reloads));
        await Until(() => _server.Reads == 2);
        Assert.Equal(0, reloads);

        _server.Publish("json", """{"Size":2}""", 1L << 52);
        await Until(() => config["Size"] == "2" && reloads == 1);
        _server.Publish("yaml", "Size: 1", 6);
        await Until(() => config["Size"] == "1" && reloads == 2);
        Assert.All(_server.Calls, call =>
        {
            Assert.Equal("Basic d2ViOnRva2VuLTE=", call.Auth);
            Assert.Contains("clientId=web-1", call.Uri.Query);
        });
    }

    /// <summary>主动重载会重新读取，但不会建立第二条订阅。释放后不再请求。</summary>
    [Fact]
    public async Task ReloadsWithoutAnotherSubscription()
    {
        _server.Set("json", """{"Size":1}""", 5);
        var config = Build();
        await Until(() => _server.Reads == 2);
        _server.Set("json", """{"Size":2}""", 6);
        config.Reload();
        Assert.Equal("2", config["Size"]);
        Assert.Equal(1, _server.Streams);
        config.Dispose();
        var reads = _server.Reads;
        _server.Publish("json", """{"Size":3}""", 7);
        await Task.Delay(100);
        Assert.Equal(reads, _server.Reads);
    }

    /// <summary>必需配置缺失或无权限时终止启动，异常指出是哪一项。</summary>
    [Theory]
    [InlineData(HttpStatusCode.OK, "不存在")]
    [InlineData(HttpStatusCode.Forbidden, "无法读取")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "无法读取")]
    public void FailsFastForRequiredConfig(HttpStatusCode status, string reason)
    {
        _server.Status = status;
        var error = Assert.Throws<InvalidOperationException>(() => Build());
        Assert.Contains(reason, error.Message);
        Assert.Contains("orders", error.Message);
        Assert.Equal(0, _server.Streams);
    }

    /// <summary>可选只表示允许缺失或暂时断网，凭据错误仍应在启动时暴露。</summary>
    [Fact]
    public void OptionalDoesNotHideDeniedAccess()
    {
        _server.Status = HttpStatusCode.Forbidden;
        Assert.Throws<InvalidOperationException>(() => Build(optional: true));
    }

    /// <summary>可选配置断网时先用本地值启动，恢复后自动生效，删除后回到本地值。</summary>
    [Fact]
    public async Task OptionalConfigFollowsRecoveryAndDeletion()
    {
        _server.Offline = true;
        using var config = Build(optional: true);
        Assert.Equal("local", config["Size"]);
        Assert.Contains(_log.Lines, line => line.Contains("暂时无法读取可选配置"));
        _server.Set("json", """{"Size":1}""", 5);
        _server.Offline = false;
        await Until(() => config["Size"] == "1");
        _server.Delete();
        await Until(() => config["Size"] == "local");
        _server.Publish("json", """{"Size":2}""", 9);
        await Until(() => config["Size"] == "2");
    }

    /// <summary>误删必需配置或发布无法展开的正文时，运行中的应用保留最后的有效值。</summary>
    [Fact]
    public async Task KeepsLastGoodValueOfRequiredConfig()
    {
        _server.Set("json", """{"Size":1}""", 5);
        using var config = Build();
        await Until(() => _server.Reads == 2);
        _server.Delete();
        await Until(() => _log.Lines.Any(line => line.Contains("已被删除，保留当前值")));
        Assert.Equal("1", config["Size"]);
        _server.Publish("json", """["secret-7"]""", 8);
        await Until(() => _log.Lines.Any(line => line.Contains("忽略配置")));
        Assert.Equal("1", config["Size"]);
        _server.Publish("json", """{"Size":3}""", 9);
        await Until(() => config["Size"] == "3");
        Assert.DoesNotContain(_log.Lines, line => line.Contains("secret-7"));
        Assert.Equal(1, _server.Streams);
    }

    /// <summary>应用的变更回调抛出异常后，后续版本仍能生效。</summary>
    [Fact]
    public async Task SurvivesFailingCallbacks()
    {
        _server.Set("json", """{"Size":1}""", 5);
        using var config = Build();
        await Until(() => _server.Reads == 2);
        using var broken = config.GetReloadToken().RegisterChangeCallback(_ => throw new InvalidOperationException("业务校验"), null);
        _server.Publish("json", """{"Size":2}""", 6);
        await Until(() => _log.Lines.Any(line => line.Contains("业务校验")));
        _server.Publish("json", """{"Size":3}""", 7);
        await Until(() => config["Size"] == "3");
        Assert.Equal(1, _server.Streams);
    }

    /// <summary>服务端数据库中断时可以用副本启动。运行中不会被副本替换，恢复后重新读取。</summary>
    [Fact]
    public async Task ServerCopiesStartTheAppButDoNotReplaceItsValues()
    {
        _server.Set("json", """{"Size":1}""", 5);
        _server.Copied = true;
        using var config = Build();
        Assert.Equal("1", config["Size"]);
        Assert.Contains(_log.Lines, line => line.Contains("副本"));
        await Until(() => _log.Lines.Any(line => line.Contains("更新中断")));
        _server.Set("json", """{"Size":2}""", 6);
        Assert.Equal("1", config["Size"]);
        _server.Copied = false;
        await Until(() => config["Size"] == "2");
    }

    /// <summary>订阅首帧会作废本地快照，读取后应重新写入，使下次断网重启仍可用。</summary>
    [Fact]
    public async Task RestartsFromSnapshotWhileOffline()
    {
        var folder = Directory.CreateTempSubdirectory("orbit-");
        try
        {
            var options = new SnapshotOptions(folder.FullName, RandomNumberGenerator.GetBytes(32), TimeSpan.FromHours(1));
            _server.Set("json", """{"Size":1}""", 5);
            using (Build(snapshots: options))
                await Until(() => _server.Reads == 2 && folder.GetFiles("*.orbit").Length == 1);

            _server.Offline = true;
            using var config = Build(snapshots: options);
            Assert.Equal("1", config["Size"]);
            Assert.Contains(_log.Lines, line => line.Contains("副本"));
            _server.Set("json", """{"Size":2}""", 6);
            _server.Offline = false;
            await Until(() => config["Size"] == "2");
        }
        finally { folder.Delete(recursive: true); }
    }
}
