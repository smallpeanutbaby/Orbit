namespace Orbit;

public sealed class Registry(Storage storage, Settings settings, TimeProvider clock) : BackgroundService
{
    private readonly object _gate = new();
    private readonly Dictionary<InstanceKey, Instance> _hosts = storage.LoadInstances().ToDictionary(h => h.Key);
    private long Now => clock.GetUtcNow().ToUnixTimeMilliseconds();

    public void Register(Inputs fields, bool update)
    {
        var key = fields.Host();
        var metadata = fields.Metadata();
        lock (_gate)
        {
            var now = Now;
            var old = Find(key, now);
            if (update && old is null) throw new ApiError(404, "实例不存在。");
            if (!update && old is not null && fields.Flag("createOnly", false))
                throw new ApiError(409, "该实例已经存在，请在服务列表中编辑。");
            var previous = update ? old : null;
            var ephemeral = fields.Flag("ephemeral", previous?.Ephemeral ?? true);
            var host = new Instance(key.Service.NamespaceId, key.Service.GroupName,
                key.Service.ServiceName, key.ClusterName, key.Ip, key.Port,
                fields.Weight(previous?.Weight ?? 1), fields.Flag("enabled", previous?.Enabled ?? true),
                fields.Flag("healthy", previous?.Healthy ?? true),
                ephemeral, metadata ?? previous?.Metadata ?? new(),
                previous?.Ephemeral == ephemeral ? previous.LastBeat : now);
            if (host.Ephemeral && old?.Ephemeral == false)
                storage.WriteInstance(key, null);
            if (!host.Ephemeral) storage.WriteInstance(key, host);
            _hosts[key] = host;
        }
    }

    public void Remove(InstanceKey key)
    {
        lock (_gate)
        {
            if (_hosts.TryGetValue(key, out var old) && !old.Ephemeral)
                storage.WriteInstance(key, null);
            _hosts.Remove(key);
        }
    }

    public bool Beat(InstanceKey key)
    {
        lock (_gate)
        {
            var now = Now;
            var host = Find(key, now);
            if (host is null) return false;
            if (host.Ephemeral) _hosts[key] = host with { LastBeat = now, Healthy = true };
            return true;
        }
    }

    public Instance Get(InstanceKey key)
    {
        lock (_gate) return Find(key, Now) ?? throw new ApiError(404, "实例不存在或已过期。");
    }

    // 请求时也检查租约，避免在两次后台清理之间返回过期实例。
    private Instance? Find(InstanceKey key, long now)
    {
        if (!_hosts.TryGetValue(key, out var h)) return null;
        if (!h.Ephemeral) return h;
        var age = now - h.LastBeat;
        if (age >= settings.ExpireAfterMs)
        {
            _hosts.Remove(key);
            return null;
        }
        return age >= settings.UnhealthyAfterMs ? h with { Healthy = false } : h;
    }

    public List<Instance> Snapshot()
    {
        lock (_gate)
        {
            var now = Now;
            var hosts = new List<Instance>();
            foreach (var key in _hosts.Keys.ToArray())
                if (Find(key, now) is { } host) hosts.Add(host);
            return hosts;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), clock);
        while (await timer.WaitForNextTickAsync(token))
        {
            lock (_gate)
            {
                var cutoff = Now - settings.ExpireAfterMs;
                foreach (var pair in _hosts)
                    if (pair.Value.Ephemeral && pair.Value.LastBeat <= cutoff)
                        _hosts.Remove(pair.Key);
            }
        }
    }
}
