using System.Buffers.Binary;
using System.Net;
using System.Text;
using Orbit.Application.Abstractions;
using Orbit.Application.Dns;
using Orbit.Application.Naming;
using Orbit.Domain.Naming;
using Orbit.UnitTests.Support;

namespace Orbit.UnitTests.Application.Dns;

/// <summary>检查名称与服务的对应关系、记录内容、长度限制和无法读取时的处理。</summary>
public sealed class DnsResolverTests
{
    private static readonly DnsSettings Settings = new DnsSettings("orbit", ["public", "prod"], 5).Check();
    private readonly TestStore _store = new();
    private readonly ManualClock _clock = new();
    private readonly DnsResolver _resolver;

    public DnsResolverTests() => _resolver = new(new Registry(_store), Settings, "alpha", _clock);

    private void Add(string service, string ip, int port = 80, string group = "DEFAULT_GROUP", string ns = "public", double weight = 1, bool healthy = true)
    {
        var key = new InstanceKey(new(ns, group, service), "DEFAULT", ip, port);
        _store.Instances[key] = Instance.Apply(key, null, new(weight, null, healthy, false, null), _store.Now);
    }

    private static byte[] Packet(string name, DnsType type, int? payload = null, int flags = 0x0100, int version = 0)
    {
        var output = new MemoryStream();
        void Number(params int[] values) { foreach (var value in values) output.Write([(byte)(value >> 8), (byte)value]); }
        Number(0x1234, flags, 1, 0, 0, payload is null ? 0 : 1);
        foreach (var label in name.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            output.WriteByte((byte)Encoding.UTF8.GetByteCount(label));
            output.Write(Encoding.UTF8.GetBytes(label));
        }
        output.WriteByte(0);
        Number((int)type, 1);
        if (payload is { } limit)
        {
            output.WriteByte(0);
            Number((int)DnsType.Opt, limit, version, 0, 0);
        }
        return output.ToArray();
    }

    private async Task<DnsReply> Ask(string name, DnsType type = DnsType.A) => await _resolver.Resolve(DnsQuery.Read(Packet(name, type))!, default);

    private async Task<string[]> Addresses(string name, DnsType type = DnsType.A)
    {
        var reply = await Ask(name, type);
        Assert.Equal(DnsCode.NoError, reply.Code);
        Assert.Equal(reply.Answers.Count == 0, reply.Zone is not null);
        return [.. reply.Answers.Select(record => new IPAddress(record.Data).ToString()).Order()];
    }

    /// <summary>默认分组和第一个命名空间可以省略，名称不区分大小写，服务名可以带点。</summary>
    [Fact]
    public async Task MapsNamesToServices()
    {
        Add("orders", "10.0.0.1");
        Add("orders", "10.0.0.2", group: "shop");
        Add("orders", "10.0.0.3", ns: "prod");
        Add("orders", "10.0.0.4", group: "shop", ns: "prod");
        Add("Shop.Billing", "10.0.0.5");
        foreach (var (name, ip) in new[]
        {
            ("orders.orbit", "10.0.0.1"), ("ORDERS.Default_Group.PUBLIC.Orbit", "10.0.0.1"), ("orders.public.orbit", "10.0.0.1"),
            ("orders.shop.orbit", "10.0.0.2"), ("orders.shop.public.orbit", "10.0.0.2"), ("orders.prod.orbit", "10.0.0.3"),
            ("orders.shop.prod.orbit", "10.0.0.4"), ("shop.billing.orbit", "10.0.0.5"), ("_http._tcp.orders.orbit", "10.0.0.1")
        })
            Assert.Equal([ip], await Addresses(name));

        Assert.Equal(DnsCode.NameError, (await Ask("missing.orbit")).Code);
        Assert.Equal(DnsCode.NameError, (await Ask("orders.hidden.orbit")).Code);
        // 存在下级名称时不能答复为不存在。
        Assert.Empty(await Addresses("shop.orbit"));
        Assert.Empty(await Addresses("prod.orbit"));
        Assert.Empty(await Addresses("orbit"));
        Assert.Equal(DnsCode.Refused, (await Ask("example.com")).Code);
        Assert.Equal(DnsCode.Refused, (await Ask("notorbit")).Code);
    }

    /// <summary>其他命名空间不能用分组名占用 prod 的名称，没有开放的命名空间查询不到。</summary>
    [Fact]
    public async Task NamespacesCannotBeImpersonated()
    {
        Add("orders", "10.0.0.66", group: "prod");
        Add("orders", "10.0.0.67", ns: "secret");
        Add("orders.prod", "10.0.0.68");
        Assert.Equal(DnsCode.NameError, (await Ask("orders.prod.orbit")).Code);
        Assert.Equal(DnsCode.NameError, (await Ask("orders.secret.orbit")).Code);
        // 写全之后仍能查询。与默认分组中带点的服务重名时，后者优先。
        Assert.Equal(["10.0.0.68"], await Addresses("orders.prod.public.orbit"));
    }

    /// <summary>只返回可用的实例。地址去重，IPv4 和 IPv6 分别答复，SRV 附带端口、权重和能再次查询的目标。</summary>
    [Fact]
    public async Task ReturnsUsableInstances()
    {
        Add("orders", "10.0.0.1", 80, weight: 1);
        Add("orders", "10.0.0.1", 81, weight: 2.5);
        Add("orders", "2001:db8::1", 82, weight: 1);
        Add("orders", "10.0.0.8", healthy: false);
        Add("orders", "10.0.0.9", weight: 0);
        Assert.Equal(["10.0.0.1"], await Addresses("orders.orbit"));
        Assert.Equal(["2001:db8::1"], await Addresses("orders.orbit", DnsType.Aaaa));
        Assert.Empty(await Addresses("orders.orbit", (DnsType)16));

        var reply = await Ask("orders.orbit", DnsType.Srv);
        var found = reply.Answers.Select(record => (Weight: BinaryPrimitives.ReadUInt16BigEndian(record.Data.AsSpan(2)),
            Port: BinaryPrimitives.ReadUInt16BigEndian(record.Data.AsSpan(4)), Target: Text(record.Data.AsSpan(6)))).OrderBy(item => item.Port).ToArray();
        const string v6 = "ip-20010db8000000000000000000000001.addr.orbit";
        Assert.Equal([(100, 80, "ip-10-0-0-1.addr.orbit"), (250, 81, "ip-10-0-0-1.addr.orbit"), (100, 82, v6)],
            found.Select(item => ((int)item.Weight, (int)item.Port, item.Target)));
        Assert.Equal(["ip-10-0-0-1.addr.orbit", v6], reply.Extra.Select(record => record.Name).Order());
        Assert.Equal(["10.0.0.1"], await Addresses("ip-10-0-0-1.addr.orbit"));
        Assert.Equal(["2001:db8::1"], await Addresses(v6, DnsType.Aaaa));
        Assert.Empty(await Addresses(v6));
        Assert.Equal(DnsCode.NameError, (await Ask("ip-10-0-0-256.addr.orbit")).Code);
    }

    /// <summary>超出 UDP 长度时返回一部分并设置截断标志，TCP 返回全部。</summary>
    [Fact]
    public async Task TruncatesLongReplies()
    {
        for (var i = 0; i < 300; i++) Add("large", $"10.0.{i / 250}.{i % 250}");
        foreach (var (payload, expected) in new[] { ((int?)null, 512), (4096, DnsWriter.MaxDatagram), (100, 512) })
        {
            var query = DnsQuery.Read(Packet("large.orbit", DnsType.A, payload))!;
            var limit = Math.Min(query.PayloadLimit, DnsWriter.MaxDatagram);
            Assert.Equal(expected, limit);
            var packet = DnsWriter.Write(query, await _resolver.Resolve(query, default), 5, limit);
            var answers = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(6));
            Assert.InRange(packet.Length, limit - 16, limit);
            Assert.InRange(answers, 25, 299);
            Assert.Equal(0x0200, BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(2)) & 0x0200);
        }
        var full = DnsQuery.Read(Packet("large.orbit", DnsType.A))!;
        var all = DnsWriter.Write(full, await _resolver.Resolve(full, default), 5, ushort.MaxValue);
        Assert.Equal(300, BinaryPrimitives.ReadUInt16BigEndian(all.AsSpan(6)));
        Assert.Equal(0x8500, BinaryPrimitives.ReadUInt16BigEndian(all.AsSpan(2)));
    }

    /// <summary>格式错误的内容得到明确的结果，任何内容都不会引发异常。</summary>
    [Fact]
    public async Task HandlesMalformedPackets()
    {
        var valid = Packet("orders.orbit", DnsType.A, 1232);
        Assert.Null(DnsQuery.Read(valid.AsSpan(0, 11)));
        Assert.Null(DnsQuery.Read(Packet("orders.orbit", DnsType.A, flags: 0x8180)));
        Assert.Equal(DnsCode.NotImplemented, DnsQuery.Read(Packet("orders.orbit", DnsType.A, flags: 0x2800))!.Problem);
        Assert.Equal(DnsCode.BadVersion, DnsQuery.Read(Packet("orders.orbit", DnsType.A, 1232, version: 1))!.Problem);
        for (var length = 12; length < valid.Length; length++) Assert.Equal(DnsCode.FormatError, DnsQuery.Read(valid.AsSpan(0, length))!.Problem);
        Assert.Equal(DnsCode.FormatError, DnsQuery.Read(Packet(string.Join('.', Enumerable.Repeat(new string('a', 60), 5)), DnsType.A))!.Problem);

        var random = new Random(7);
        for (var i = 0; i < 20_000; i++)
        {
            var packet = (byte[])valid.Clone();
            for (var change = random.Next(1, 4); change > 0; change--) packet[random.Next(packet.Length)] = (byte)random.Next(256);
            if (DnsQuery.Read(packet) is not { } query) continue;
            var reply = DnsWriter.Write(query, await _resolver.Resolve(query, default), 5, 512);
            Assert.InRange(reply.Length, 12, 512);
            Assert.Equal(query.Id, BinaryPrimitives.ReadUInt16BigEndian(reply));
        }
    }

    /// <summary>新服务在一秒内可以查询，大量错误的名称不会反复读取数据库。</summary>
    [Fact]
    public async Task RefreshesNames()
    {
        Assert.Equal(DnsCode.NameError, (await Ask("late.orbit")).Code);
        Add("late", "10.0.0.1");
        var reads = _store.Reads;
        for (var i = 0; i < 50; i++) Assert.Equal(DnsCode.NameError, (await Ask($"late{i}.orbit")).Code);
        Assert.Equal(reads, _store.Reads);
        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(["10.0.0.1"], await Addresses("late.orbit"));
    }

    /// <summary>无法读取数据库时使用最近一次的结果，从未查询过的服务才会失败。</summary>
    [Fact]
    public async Task KeepsLastResultWhileUnavailable()
    {
        Add("orders", "10.0.0.1");
        Add("billing", "10.0.0.2");
        Assert.Equal(["10.0.0.1"], await Addresses("orders.orbit"));
        _store.ReadGate = Task.FromException(new StorageUnavailableException());
        _clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(["10.0.0.1"], await Addresses("orders.orbit"));
        Assert.Equal(DnsCode.NameError, (await Ask("missing.orbit")).Code);
        await Assert.ThrowsAsync<StorageUnavailableException>(() => Ask("billing.orbit"));
        _clock.Advance(TimeSpan.FromMinutes(31));
        await Assert.ThrowsAsync<StorageUnavailableException>(() => Ask("orders.orbit"));
        _store.ReadGate = null;
        Assert.Equal(["10.0.0.2"], await Addresses("billing.orbit"));
    }

    /// <summary>后缀、命名空间和缓存时间在启动时核对。</summary>
    [Fact]
    public void ChecksSettings()
    {
        foreach (var suffix in new[] { "", ".orbit", "orbit.", "a b", "-orbit", new string('a', 64) })
            Assert.Throws<InvalidOperationException>(() => new DnsSettings(suffix, ["public"], 5).Check());
        Assert.Throws<InvalidOperationException>(() => new DnsSettings("orbit", [], 5).Check());
        Assert.Throws<InvalidOperationException>(() => new DnsSettings("orbit", ["public"], 301).Check());
    }

    private static string Text(ReadOnlySpan<byte> name)
    {
        var labels = new List<string>();
        for (var at = 0; name[at] > 0; at += name[at] + 1) labels.Add(Encoding.ASCII.GetString(name.Slice(at + 1, name[at])));
        return string.Join('.', labels);
    }
}
