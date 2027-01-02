using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Orbit.Application.Abstractions;
using Orbit.Application.Naming;
using Orbit.Application.Streaming;
using Orbit.Domain.Naming;

namespace Orbit.Application.Dns;

/// <summary>
/// 把名称解析为服务的实例。只返回健康、启用且权重大于零的实例，与服务查询使用同一套规则和保护阈值。
/// 暂时无法读取时使用最近一次的结果，地址可能已经变化，但好过所有调用同时失败。
/// </summary>
public sealed class DnsResolver(Registry registry, DnsSettings settings, string clusterId, TimeProvider? clock = null)
{
    private const string AddressGroup = ".addr";

    // 名称不存在时重新读取的最短间隔，避免大量错误的名称反复查询数据库。
    private static readonly TimeSpan NamesInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan NamesLifetime = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan StaleLifetime = TimeSpan.FromMinutes(30);

    // 解析器通常等待 2 到 5 秒，需要在此之前答复。
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(1.5);
    private static readonly InstanceFilter Available = new([], true);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly UserScope _scope = new(clusterId, "dns");
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<ServiceKey, (Instance[] Hosts, long At)> _recent = new();
    private readonly DnsRecord _zone = Zone(settings);
    private volatile DnsNames? _names;
    private long _namesAt;

    /// <summary>答复一次查询。</summary>
    /// <exception cref="Exception">无法读取服务，也没有可用的最近结果。</exception>
    public async Task<DnsReply> Resolve(DnsQuery query, CancellationToken cancel)
    {
        if (query.Problem != DnsCode.NoError) return DnsReply.Of(query.Problem);
        if (query.Name.Equals(settings.Suffix, StringComparison.OrdinalIgnoreCase))
            return query.Type == DnsType.Soa ? new(DnsCode.NoError, [_zone], []) : Empty;
        if (!query.Name.EndsWith("." + settings.Suffix, StringComparison.OrdinalIgnoreCase)) return DnsReply.Of(DnsCode.Refused);

        var name = Service(query.Name[..^(settings.Suffix.Length + 1)]);
        if (ParseTarget(name) is { } target)
            return Record(target) is var (type, data) && type == query.Type ? new(DnsCode.NoError, [new(null, type, data)], []) : Empty;
        if (await Find(name, cancel) is not { } key)
            return _names!.IsParent(name) ? Empty : new(DnsCode.NameError, [], [], _zone);
        return query.Type switch
        {
            DnsType.A or DnsType.Aaaa => Addresses(await Hosts(key, cancel), query.Type),
            DnsType.Srv => Endpoints(await Hosts(key, cancel)),
            _ => Empty
        };
    }

    private DnsReply Empty => new(DnsCode.NoError, [], [], _zone);

    // 部分程序按 _http._tcp.orders 的形式查询 SRV，前两段只表示协议。
    private static string Service(string name)
    {
        var parts = name.Split('.', 3);
        return parts is [['_', ..], var protocol, var rest] && protocol.ToLowerInvariant() is "_tcp" or "_udp" ? parts[2] : name;
    }

    private async Task<ServiceKey?> Find(string name, CancellationToken cancel)
    {
        var held = _names;
        var age = held is null ? TimeSpan.MaxValue : _clock.GetElapsedTime(Interlocked.Read(ref _namesAt));
        if (held?.Find(name) is { } known && age < NamesLifetime) return known;
        if (age >= NamesInterval) held = await Refresh(held, cancel);
        return held!.Find(name);
    }

    private async Task<DnsNames> Refresh(DnsNames? seen, CancellationToken cancel)
    {
        await _gate.WaitAsync(cancel);
        try
        {
            // 等待期间其他查询可能已经更新过。
            if (_names is { } other && other != seen) return other;
            using var timeout = Limit(cancel);
            try
            {
                var services = new List<ServiceKey>();
                foreach (var ns in settings.Namespaces) services.AddRange(await registry.Names(_scope, ns, timeout.Token));
                _names = new(settings.Namespaces, services);
                foreach (var key in _recent.Keys)
                    if (!_names.Contains(key)) _recent.TryRemove(key, out _);
            }
            catch (Exception) when (seen is not null && !cancel.IsCancellationRequested)
            {
                // 沿用原来的对照，一个间隔之后再试。
            }
            Interlocked.Exchange(ref _namesAt, _clock.GetTimestamp());
            return _names!;
        }
        finally { _gate.Release(); }
    }

    private async Task<Instance[]> Hosts(ServiceKey key, CancellationToken cancel)
    {
        using var timeout = Limit(cancel);
        try
        {
            var found = await registry.Discover(_scope, key, Available, timeout.Token, recent: true);
            Instance[] hosts = [.. found.Items.Select(item => item.Host)];
            _recent[key] = (hosts, _clock.GetTimestamp());
            return hosts;
        }
        catch (Exception) when (!cancel.IsCancellationRequested && _recent.TryGetValue(key, out var last) &&
            _clock.GetElapsedTime(last.At) < StaleLifetime)
        {
            return last.Hosts;
        }
    }

    private static CancellationTokenSource Limit(CancellationToken cancel)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        source.CancelAfter(ReadTimeout);
        return source;
    }

    // 多数程序只使用第一个地址，每次打乱顺序才能分散到各个实例。
    private DnsReply Addresses(Instance[] hosts, DnsType type)
    {
        DnsRecord[] records = [.. hosts.Select(host => Record(IPAddress.Parse(host.Ip))).Where(record => record.Type == type)
            .DistinctBy(record => Convert.ToHexString(record.Data)).Select(record => new DnsRecord(null, type, record.Data))];
        if (records.Length == 0) return Empty;
        Random.Shared.Shuffle(records);
        return new(DnsCode.NoError, records, []);
    }

    private DnsReply Endpoints(Instance[] hosts)
    {
        if (hosts.Length == 0) return Empty;
        hosts = [.. hosts];
        Random.Shared.Shuffle(hosts);
        // 协议只接受 0 到 65535 的整数，带小数的权重按比例放大。
        var scale = hosts.All(host => double.IsInteger(host.Weight)) ? 1 : Math.Min(100, ushort.MaxValue / hosts.Max(host => host.Weight));
        var (answers, extra) = (new List<DnsRecord>(hosts.Length), new Dictionary<string, DnsRecord>());
        foreach (var host in hosts)
        {
            var address = IPAddress.Parse(host.Ip);
            var target = Target(address) + AddressGroup + "." + settings.Suffix;
            var data = new MemoryStream();
            DnsWriter.Number(data, 0);
            DnsWriter.Number(data, Math.Max(1, (int)Math.Round(host.Weight * scale)));
            DnsWriter.Number(data, host.Port);
            data.Write(DnsWriter.Encode(target));
            answers.Add(new(null, DnsType.Srv, data.ToArray()));
            var (type, bytes) = Record(address);
            extra[target] = new(target, type, bytes);
        }
        return new(DnsCode.NoError, answers, [.. extra.Values]);
    }

    private static (DnsType Type, byte[] Data) Record(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        return (address.AddressFamily == AddressFamily.InterNetwork ? DnsType.A : DnsType.Aaaa, address.GetAddressBytes());
    }

    // SRV 记录的目标必须是名称，因此为每个地址提供一个能直接换算的名称。
    private static string Target(IPAddress address)
    {
        var (type, data) = Record(address);
        return "ip-" + (type == DnsType.A ? string.Join('-', data) : Convert.ToHexStringLower(data));
    }

    private static IPAddress? ParseTarget(string name)
    {
        if (!name.StartsWith("ip-", StringComparison.OrdinalIgnoreCase) || !name.EndsWith(AddressGroup, StringComparison.OrdinalIgnoreCase))
            return null;
        var text = name[3..^AddressGroup.Length];
        if (text.Length == 32 && text.All(char.IsAsciiHexDigit)) return new(Convert.FromHexString(text));
        var parts = text.Split('-');
        var bytes = new byte[4];
        for (var i = 0; i < 4; i++)
            if (parts.Length != 4 || !byte.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out bytes[i])) return null;
        return new(bytes);
    }

    private static DnsRecord Zone(DnsSettings settings)
    {
        var data = new MemoryStream();
        data.Write(DnsWriter.Encode("ns." + settings.Suffix));
        data.Write(DnsWriter.Encode("hostmaster." + settings.Suffix));
        // 依次为版本、刷新、重试、过期和没有记录时的缓存时间。没有从服务器，只有最后一项会用到。
        foreach (var value in new[] { 1, 3600, 600, 86_400, settings.TtlSeconds })
        {
            DnsWriter.Number(data, value >> 16);
            DnsWriter.Number(data, value);
        }
        return new(settings.Suffix, DnsType.Soa, data.ToArray());
    }
}
