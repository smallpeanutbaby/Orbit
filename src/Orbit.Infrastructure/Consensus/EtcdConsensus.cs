using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Orbit.Application.Clusters;
using Orbit.Domain.Clusters;
using Orbit.Domain.Common;

namespace Orbit.Infrastructure.Consensus;

/// <summary>由 etcd 的 Raft 组排序数据库写入权。业务数据及审计仍在同一 SQL 事务中提交。</summary>
public sealed class EtcdConsensus : IWriteConsensus, IDisposable
{
    private readonly EtcdGateway _gateway;
    private readonly Lock _gate = new();
    private string[] _voters = [];
    private (long Started, Task Reply) _recheck = (0, Task.CompletedTask);

    /// <summary>地址列表以逗号分隔。关闭模式不建立网络连接。</summary>
    public EtcdConsensus(string? endpoints, string? token)
    {
        _gateway = new(endpoints, token);
        if (token is not null && _gateway.Endpoints.Length == 0)
            throw new InvalidOperationException("共识令牌需要同时配置 etcd 地址。");
    }

    /// <inheritdoc />
    public string? Group { get; private set; }

    private static string Encode(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value));
    private static string Key(string cluster) => Encode("/orbit/v1/writers/" + cluster);

    /// <summary>启动时取得真实投票集合，排除学习节点。不能把重复地址计作多张票。</summary>
    public async Task Initialize(CancellationToken ct)
    {
        if (_gateway.Endpoints.Length == 0) return;
        var result = await _gateway.Request("v3/cluster/member/list", new { linearizable = true }, null, ct);
        Group = result.GetProperty("header").GetProperty("cluster_id").GetString()
            ?? throw EtcdGateway.Unavailable();
        _voters = Voters(result);
        if (_voters.Length < 3) throw new InvalidOperationException("多数派写入需要至少三个正式投票成员。");
        var seen = await Probe(ct);
        if (seen.Any(row => row.GetProperty("header").GetProperty("cluster_id").GetString() != Group))
            throw new InvalidOperationException("配置的 etcd 地址指向不同集群。");
    }

    private static string[] Voters(JsonElement members) => members.GetProperty("members").EnumerateArray()
        .Where(m => !m.TryGetProperty("isLearner", out var learner) || !learner.GetBoolean())
        .Select(m => m.GetProperty("ID").GetString()!).Distinct().Order().ToArray();

    /// <inheritdoc />
    public async Task<long> Ready(string cluster, CancellationToken ct)
    {
        if (Group is not null && _gateway.Stalled()) await Recheck(cluster, Stopwatch.GetTimestamp(), ct);
        return Stopwatch.GetTimestamp();
    }

    // 并发写入共用一次探测，避免多数派恢复时被积压的请求冲击。单个调用方取消不影响其他等待者。
    private async Task Recheck(string cluster, long arrived, CancellationToken ct)
    {
        while (true)
        {
            (long Started, Task Reply) recheck;
            lock (_gate)
            {
                if (_recheck.Reply.IsCompleted)
                    _recheck = (Stopwatch.GetTimestamp(), _gateway.Request("v3/kv/range", new { key = Key(cluster) },
                        Group, CancellationToken.None));
                recheck = _recheck;
            }
            try
            {
                await recheck.Reply.WaitAsync(ct);
                return;
            }
            // 到达之前开始的探测失败时再查一次，它可能错过刚恢复的多数派。
            catch (Fault) when (recheck.Started < arrived) { }
        }
    }

    /// <inheritdoc />
    public async Task<WriteFence> Confirm(string cluster, WriteFence current, string owner, CancellationToken ct,
        long ready = long.MaxValue)
    {
        if (Group is null || Group != current.QuorumId) throw EtcdGateway.Unavailable();
        // 排队等锁期间多数派已中断。立即释放锁，不再逐个等待超时。
        if (_gateway.Stalled(ready)) throw EtcdGateway.Unavailable();
        var key = Key(cluster);
        // 首次登记可能在收到应答前断线。重试时也允许此前已成功登记的同一数据库继续写入。
        if (current.Confirmed == 0 && owner == current.OwnerId)
        {
            var initial = await Compare(key, new { key, target = "VERSION", version = "0" }, owner, ct);
            if (initial.HasValue) return current.Advance(Group, owner, initial.Value);
        }
        var revision = await Compare(key, new { key, target = "VALUE", value = Encode(current.OwnerId) }, owner, ct);
        // 提升成功后本地提交可能失败。仅持有目标备库持久化标识的重试才可完成交接。
        if (revision is null && owner != current.OwnerId)
            revision = await Compare(key, new { key, target = "VALUE", value = Encode(owner) }, owner, ct);
        return current.Advance(Group, owner, revision ?? throw EtcdGateway.Unavailable());
    }

    private async Task<long?> Compare(string key, object condition, string owner, CancellationToken ct)
    {
        var body = new
        {
            compare = new[] { condition },
            success = new[] { new { request_put = new { key, value = Encode(owner) } } }
        };
        var reply = await _gateway.Request("v3/kv/txn", body, Group, ct);
        if (!reply.TryGetProperty("succeeded", out var ok) || !ok.GetBoolean()) return null;
        return long.Parse(reply.GetProperty("header").GetProperty("revision").GetString()!,
            System.Globalization.CultureInfo.InvariantCulture);
    }

    private async Task<JsonElement[]> Probe(CancellationToken ct)
    {
        var rows = await Task.WhenAll(_gateway.Endpoints.Select(endpoint =>
            _gateway.Send(endpoint, "v3/maintenance/status", new { }, ct)));
        return rows.OfType<JsonElement>().Where(r => r.TryGetProperty("header", out _)).ToArray();
    }

    /// <inheritdoc />
    public async Task<ConsensusStatus> Status(string cluster, string node, WriteFence? fence, CancellationToken ct)
    {
        if (fence is null) return new(false, cluster, node, null, 0, 0, [], true, 0);
        if (Group != fence.QuorumId) throw new Fault(ErrorCode.ClusterMismatch, "请通过连接目标共识组的入口查询。");
        var replies = (await Probe(ct)).Where(r => r.GetProperty("header").GetProperty("cluster_id").GetString() == Group)
            .OrderByDescending(r => Term(r)).ToArray();
        var online = replies.Select(r => r.GetProperty("header").GetProperty("member_id").GetString()).ToHashSet();
        var writable = false;
        var voters = Volatile.Read(ref _voters);
        try
        {
            // 线性化读取确认共识组仍能取得多数，且写入身份尚未交接。不能从探活数量推断写权限。
            var membership = await _gateway.Request("v3/cluster/member/list", new { linearizable = true }, Group, ct);
            voters = Voters(membership);
            Volatile.Write(ref _voters, voters);
            var range = await _gateway.Request("v3/kv/range", new { key = Key(cluster) }, Group, ct);
            writable = range.TryGetProperty("kvs", out var values) && values.GetArrayLength() == 1 &&
                values[0].GetProperty("value").GetString() == Encode(fence.OwnerId);
        }
        catch (Fault error) when (error.Kind == Failure.Unavailable) { }
        var leader = replies.Length > 0 && replies[0].TryGetProperty("leader", out var id) ? id.GetString() : null;
        return new(true, cluster, node, leader, replies.Length == 0 ? 0 : Term(replies[0]),
            voters.Length / 2 + 1, voters.Select(id => new ConsensusMember(id, online.Contains(id))).ToArray(),
            writable, fence.Confirmed);
    }

    private static long Term(JsonElement reply) =>
        long.TryParse(reply.GetProperty("raftTerm").GetString(), out var term) ? term : 0;

    /// <summary>释放共识网关连接池。</summary>
    public void Dispose() => _gateway.Dispose();
}
