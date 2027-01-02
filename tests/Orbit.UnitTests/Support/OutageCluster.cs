using System.Text.Json;
using Orbit.Application.Abstractions;
using Orbit.Application.Outage;
using Orbit.Domain.Clusters;
using Orbit.Domain.Naming;

namespace Orbit.UnitTests.Support;

/// <summary>共用一个数据库、可以互相发送消息的几个节点。时间只在用例推进时前进，后台任务由用例逐轮执行。</summary>
internal sealed class OutageCluster : IPeerLink
{
    private static readonly UserScope Scope = new("alpha", "web");
    private readonly ManualClock _clock = new();
    private readonly HashSet<string> _unreachable = [];
    private readonly HashSet<(string From, string To)> _severed = [];
    private volatile string? _muted;

    internal OutageCluster(params string[] names)
    {
        Nodes = names.ToDictionary(name => name, name => new OutageNode(Store, name, this, _clock));
        Store.Change(data =>
        {
            foreach (var name in names)
                data.Members[name] = new("alpha", name, "http://" + name, "1", data.Now, 10_000, OutageNode.Session(name), PeerAddress: "http://" + name);
        });
    }

    internal FeedStore Store { get; } = new();
    internal Dictionary<string, OutageNode> Nodes { get; private init; }

    /// <summary>断开一个节点与其他节点之间的网络。</summary>
    internal void Isolate(string name, bool isolated = true)
    {
        lock (_unreachable) _ = isolated ? _unreachable.Add(name) : _unreachable.Remove(name);
    }

    /// <summary>只断开一个节点到另一个节点的方向。</summary>
    internal void Sever(string from, string to, bool severed = true)
    {
        lock (_unreachable) _ = severed ? _severed.Add((from, to)) : _severed.Remove((from, to));
    }

    /// <summary>把此后注册的实例租约改为指定时长。</summary>
    internal LeasePolicy Lease { init => Nodes = Nodes.Keys.ToDictionary(name => name, name => new OutageNode(Store, name, this, _clock, value)); }

    /// <summary>节点崩溃后立即重新启动，等待上次启动的记录到期。</summary>
    internal void Restart(string name) => Nodes[name] = new(Store, name, this, _clock, joined: false);

    /// <summary>推进时间。数据库可用时，能访问它的节点照常续约。</summary>
    internal void Advance(int ms)
    {
        _clock.Advance(TimeSpan.FromMilliseconds(ms));
        Store.Change(data =>
        {
            data.Now += ms;
            if (Store.Down) return;
            foreach (var (name, node) in Nodes)
            {
                if (node.Cut || !node.Joined) continue;
                data.Members[name] = data.Members[name] with { LastSeen = data.Now };
                node.Outage.Written();
            }
        });
    }

    /// <summary>各节点的后台任务同时执行一轮。</summary>
    internal Task Round(params string[] names) =>
        Task.WhenAll((names.Length == 0 ? Nodes.Values : names.Select(name => Nodes[name])).Select(node => node.Outage.RunRoundAsync(default)));

    /// <summary>后台任务先发现中断并联系其他节点，再核对是否恢复。</summary>
    internal async Task Settle(params string[] names)
    {
        await Round(names);
        await Round(names);
    }

    /// <summary>其他节点的消息不再到达此节点，它发出的消息不受影响。</summary>
    internal void Mute(string? name) => _muted = name;

    internal static InstanceKey Key(int port, string service = "orders") => new(new("prod", "shop", service), "hz", "10.0.0.1", port);

    internal Task<Instance> Register(string node, int port, bool ephemeral = true, double weight = 1, bool update = false) =>
        Nodes[node].Registry.Register(Scope, Key(port), new(weight, null, null, ephemeral, null), update, default);

    internal Task<int?> Beat(string node, int port) => Nodes[node].Registry.Renew(Scope, Key(port), default);

    internal Task<bool> Remove(string node, int port) => Nodes[node].Registry.Remove(Scope, Key(port), default);

    /// <summary>返回实例端口，healthy 为真时只返回健康的实例。</summary>
    internal async Task<List<int>> Ports(string node, bool healthy = true) =>
        [.. (await Nodes[node].Registry.Discover(Scope, Key(0).Service, new([], healthy), default)).Items.Select(item => item.Host.Port)];

    public async Task<PeerReply> Send(Member self, Member peer, PeerMessage message, CancellationToken ct)
    {
        lock (_unreachable)
            if (_unreachable.Contains(self.NodeId) || _unreachable.Contains(peer.NodeId) || _muted == peer.NodeId ||
                _severed.Contains((self.NodeId, peer.NodeId))) throw new HttpRequestException("无法连接");
        // 经过与真实请求相同的编码，确认内容没有丢失。
        var received = JsonSerializer.Deserialize<PeerMessage>(JsonSerializer.Serialize(message, JsonSerializerOptions.Web), JsonSerializerOptions.Web)!;
        return await Nodes[peer.NodeId].Outage.Receive(received, ct) ?? throw new HttpRequestException("消息重复");
    }
}
