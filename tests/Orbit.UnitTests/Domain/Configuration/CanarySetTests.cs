using Orbit.Domain.Common;
using Orbit.Domain.Configuration;

namespace Orbit.UnitTests.Domain.Configuration;

/// <summary>检查多个候选的判断顺序、比例的包含关系和不会生效的组合。</summary>
public sealed class CanarySetTests
{
    private static readonly ConfigKey Key = new("prod", "shop", "theme");

    private static Canary Item(long id, int percentage, int priority = Canary.DefaultPriority, params string[] ips) =>
        new(Key, id, percentage, 7, ips.Length == 0 ? null : CanaryTargets.Create(ips, null), priority);

    private static ConfigReader Reader(int number, string? ip = null) =>
        new($"device-{number}", ip is null ? null : System.Net.IPAddress.Parse(ip), ClientLabels.None);

    /// <summary>优先级高的先判断。优先级相同时后提交的在前，与传入顺序无关。</summary>
    [Fact]
    public void ChoosesByPriorityThenByNewest()
    {
        var set = CanarySet.Of([Item(1, 99), Item(3, 0, 10, "10.0.1.8"), Item(2, 0, 80, "10.0.1.0/24")]);
        Assert.Equal(2, set.Match(Reader(1, "10.0.1.8"), 7)?.Id);
        Assert.Equal(1, Enumerable.Range(0, 200).Select(i => set.Match(Reader(i, "10.0.9.9"), 7)?.Id).First(id => id is not null));
        Assert.Equal(5, CanarySet.Of([Item(4, 0, 50, "10.0.1.8"), Item(5, 0, 50, "10.0.1.8")]).Match(Reader(1, "10.0.1.8"), 7)?.Id);
        Assert.Null(set.Match(ConfigReader.Anonymous, 7));
        Assert.Null(set.Match(Reader(1, "10.0.1.8"), 8));
    }

    /// <summary>10% 优先于 30% 时，前者得到 10%，后者得到剩下的 20%。先结束哪一个，都不会让其他客户端改变结果。</summary>
    [Fact]
    public void PercentagesShareTheSameBuckets()
    {
        var first = Item(1, 10, 80);
        var second = Item(2, 30);
        var set = CanarySet.Of([first, second]);
        var counts = new Dictionary<long, int>();
        for (var i = 0; i < 4000; i++)
        {
            var reader = Reader(i);
            var hit = set.Match(reader, 7)?.Id ?? 0;
            counts[hit] = counts.GetValueOrDefault(hit) + 1;
            if (hit == 1) Assert.True(second.Matches(reader, 7));
            if (hit == 0) Assert.False(second.Matches(reader, 7));
        }
        Assert.InRange(counts[1], 320, 480);
        Assert.InRange(counts[2], 680, 920);
    }

    [Fact]
    public void RejectsCandidatesThatNoClientWouldReach()
    {
        var active = CanarySet.Of([Item(1, 20), Item(2, 0, 50, "10.0.1.8")]);
        active.EnsureCanAdd(Item(3, 10));
        active.EnsureCanAdd(Item(3, 50, 10));
        active.EnsureCanAdd(Item(3, 0, 10, "10.0.1.9"));
        // 指定的客户端可能不在比例之内，不能只凭比例判断。
        active.EnsureCanAdd(Item(3, 5, 10, "10.0.3.0/24"));

        void Rejects(Canary next, string message)
        {
            var fault = Assert.Throws<Fault>(() => active.EnsureCanAdd(next));
            Assert.Equal(ErrorCode.ConfigCanaryActive, fault.Code);
            Assert.StartsWith(message, fault.Message);
        }
        Rejects(Item(3, 20, 10), "灰度 #1 会先命中");
        Rejects(Item(3, 20), "批准后灰度 #1 不再命中");
        Rejects(Item(3, 0, 10, "10.0.1.8"), "灰度 #2 会先命中");
        Rejects(Item(3, 5, 90, "10.0.1.8"), "批准后灰度 #2 不再命中");
        active = CanarySet.Of(Enumerable.Range(1, CanarySet.MaxActive).Select(i => Item(i, 0, 50, $"10.0.1.{i}")));
        Rejects(Item(30, 0, 50, "10.0.2.1"), "一个配置最多同时有 10 个灰度");
    }

    [Fact]
    public void ComparesByContent()
    {
        Assert.Equal(CanarySet.Of([Item(1, 20), Item(2, 0, 50, "10.0.1.8")]), CanarySet.Of([Item(2, 0, 50, "10.0.1.8"), Item(1, 20)]));
        Assert.NotEqual(CanarySet.Of([Item(1, 20)]), CanarySet.Of([Item(1, 20, 60)]));
        Assert.Same(CanarySet.Empty, CanarySet.Of([]));
        Assert.NotEqual(CanarySet.Empty, CanarySet.Of([Item(1, 20)]));
    }
}
