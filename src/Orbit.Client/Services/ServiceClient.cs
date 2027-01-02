using System.Diagnostics;
using System.Net;
using System.Runtime.CompilerServices;
using Orbit.Client.Http;
using Orbit.Client.Overrides;
using Orbit.Client.Snapshots;

namespace Orbit.Client.Services;

/// <summary>管理服务注册、心跳和实例发现。仅显式托管时启动自动续约。</summary>
public sealed class ServiceClient
{
    private readonly OrbitTransport _transport;
    private readonly string? _clientId;
    private readonly string? _appId;

    /// <summary>订阅到的实例列表变空时是否继续使用最后一份，由 OrbitClient 在构造时设置。</summary>
    internal bool EmptyProtection { get; set; }
    internal OverrideFile? Overrides { get; set; }

    internal ServiceClient(OrbitTransport transport, string? clientId, string? appId) =>
        (_transport, _clientId, _appId) = (transport, clientId, appId);

    /// <summary>仅创建新实例，重复注册返回 409。未指定持久性时使用临时租约。</summary>
    public Task<ServiceInstance> RegisterAsync(InstanceKey key, InstanceSettings? settings = null,
        CancellationToken ct = default) => WriteAsync(HttpMethod.Post, key, settings ?? new(), null, ct);

    internal Task<TimeSpan?> HoldAsync(InstanceKey key, string generation, Action opened, CancellationToken ct) =>
        EventStream.HoldAsync(_transport, key.Query(ApiRoute.InstanceConnection, ("registration", generation)), opened, ct);

    internal void PreferNext() => _transport.PreferNext();

    /// <summary>注册并托管临时租约，地址已被占用时立即返回 409。调用方负责异步释放返回的会话，并检查其 Completion。</summary>
    /// <param name="key">该进程独占的实例地址。</param>
    /// <param name="settings">注册设置。SDK 用保留键 orbit.registration 请求服务端分配本次注册代次。</param>
    /// <param name="ct">取消首次注册或停止后台续约。释放时使用独立超时进行条件注销。</param>
    public Task<ServiceRegistration> MaintainAsync(InstanceKey key, InstanceSettings? settings = null,
        CancellationToken ct = default) => MaintainAsync(key, settings, TimeSpan.Zero, ct);

    /// <summary>注册并托管临时租约。同地址的旧租约尚未过期时，最多等待指定时间再注册，用于进程崩溃后的快速重启。</summary>
    /// <remarks>只等待旧实例过期或注销，不会覆盖它。旧进程仍在续约时，等待结束后抛出原始 409。持久实例不会过期，立即抛出 409。</remarks>
    /// <param name="key">该进程独占的实例地址。</param>
    /// <param name="settings">注册设置，null 使用默认值。</param>
    /// <param name="takeoverTimeout">等待旧租约结束的上限，应大于服务端的 ExpireAfterMs。零表示不等待。</param>
    /// <param name="ct">取消等待、首次注册或停止后台续约。</param>
    public async Task<ServiceRegistration> MaintainAsync(InstanceKey key, InstanceSettings? settings,
        TimeSpan takeoverTimeout, CancellationToken ct)
    {
        if (takeoverTimeout < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(takeoverTimeout));
        settings ??= new();
        if (settings.Ephemeral is false) throw new ArgumentException("只能托管临时实例。", nameof(settings));
        // 拷贝调用方的元数据，防止断线重建时意外使用运行中编辑过的字典。
        var metadata = new Dictionary<string, string>(settings.Metadata ?? new Dictionary<string, string>());
        if (!metadata.TryAdd(ServiceRegistration.OwnerKey, Guid.NewGuid().ToString("N")))
            throw new ArgumentException("orbit.registration 是托管实例的保留字段。", nameof(settings));
        var owned = settings with { Metadata = metadata, Ephemeral = true, RemoveOnDisconnect = false };
        var started = Stopwatch.GetTimestamp();
        for (var failed = 1; ;)
        {
            try
            {
                var initial = await RegisterAsync(key, owned, ct).ConfigureAwait(false);
                return new(this, key, owned, initial, settings.RemoveOnDisconnect, ct);
            }
            // 单个节点可能断开了数据库，换一个节点再试。上次注册其实已经生效时会返回 409，随后按等待时限处理。
            catch (Exception ex) when (!ct.IsCancellationRequested && OrbitTransport.IsRetryable(ex))
            {
                PreferNext();
                if (takeoverTimeout == TimeSpan.Zero || failed++ >= _transport.NodeCount) throw;
            }
            // 旧版服务端没有错误码。其他原因的冲突不会随旧租约到期而消失，直接交给调用方。
            catch (OrbitException ex) when (ex.StatusCode == HttpStatusCode.Conflict &&
                ex.Code is null or OrbitErrorCodes.InstanceExists && takeoverTimeout > TimeSpan.Zero)
            {
                // 仅在确认地址已空出后再次创建。期间被其他进程抢先注册时继续等待，直到用完时限。
                if (!await WaitForVacancyAsync(key, started, takeoverTimeout, ct).ConfigureAwait(false)) throw;
            }
        }
    }

    // 用只读查询等待，避免反复争用命名空间的写入锁。服务端已按数据库时间排除过期租约。
    private async Task<bool> WaitForVacancyAsync(InstanceKey key, long started, TimeSpan timeout, CancellationToken ct)
    {
        var delay = TimeSpan.FromMilliseconds(250);
        for (var last = false; !last;)
        {
            var remaining = timeout - Stopwatch.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero) return false;
            // 剩余时间不足一个间隔时只再查一次。计时器按毫秒截断，不能靠剩余时间归零来结束循环。
            last = remaining <= delay;
            await Task.Delay(last ? remaining : delay, ct).ConfigureAwait(false);
            delay = TimeSpan.FromSeconds(1);
            try
            {
                if (!(await GetAsync(key, ct).ConfigureAwait(false)).Ephemeral) return false;
            }
            catch (OrbitException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return true; }
            catch (Exception ex) when (!ct.IsCancellationRequested && OrbitTransport.IsRetryable(ex))
            {
                if (!OrbitTransport.IsTransient(ex)) PreferNext();
            }
        }
        return false;
    }

    /// <summary>只更新明确提供的属性。传入读取时的状态标记可以检测并发编辑。</summary>
    public Task<ServiceInstance> UpdateAsync(InstanceKey key, InstanceSettings settings,
        string? expectedState = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return WriteAsync(HttpMethod.Patch, key, settings, expectedState, ct);
    }

    private Task<ServiceInstance> WriteAsync(HttpMethod method, InstanceKey key, InstanceSettings settings,
        string? expectedState, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (settings.RemoveOnDisconnect)
            throw new ArgumentException("RemoveOnDisconnect 只能用于托管的实例，请使用 MaintainAsync 或 AddRegistration。", nameof(settings));
        return _transport.SendAsync<ServiceInstance>(method, ApiRoute.Instances, Payload(key, settings, expectedState), ct);
    }

    // 创建和更新使用相同的顶层字段。空属性会被序列化器省略，false 和零权重会保留。
    private static object Payload(InstanceKey key, InstanceSettings settings, string? expectedState)
    {
        key.Validate();
        return new
        {
            key.NamespaceId, key.Group, key.Service, key.Zone, key.Ip, key.Port,
            settings.Weight, settings.Enabled, settings.Healthy, settings.Ephemeral, settings.Metadata, expectedState
        };
    }

    /// <summary>一次注册多个实例，任何一个失败时全部不生效。每批最多 100 个，须属于同一命名空间。</summary>
    /// <returns>按传入顺序返回注册后的实例。</returns>
    public Task<IReadOnlyList<ServiceInstance>> RegisterAllAsync(IEnumerable<InstanceChange> items, CancellationToken ct = default) =>
        SaveAllAsync("register", items, ct);

    /// <summary>一次更新多个实例，只修改明确提供的属性，任何一个失败时全部不生效。每批最多 100 个。</summary>
    /// <returns>按传入顺序返回更新后的实例。</returns>
    public Task<IReadOnlyList<ServiceInstance>> UpdateAllAsync(IEnumerable<InstanceChange> items, CancellationToken ct = default) =>
        SaveAllAsync("update", items, ct);

    /// <summary>一次注销多个实例，已经不存在的直接跳过。每批最多 100 个。</summary>
    /// <returns>实际注销的数量。</returns>
    public async Task<int> UnregisterAllAsync(IEnumerable<InstanceChange> items, CancellationToken ct = default) =>
        (await BatchAsync("remove", items, ct).ConfigureAwait(false)).Count;

    /// <summary>
    /// 为一批实例地址保存长期有效的设置，优先于应用自己提交的值。应用重启并重新注册后仍然有效，直到调用 RestoreAllAsync。
    /// </summary>
    /// <remarks>
    /// 只能设置权重、启用状态和元数据，没有提供的字段保留之前的覆盖。实例还没有注册时也可以保存。
    /// 每批最多 100 个，任何一个失败时全部不生效。需要服务端 0.0.7 或更高版本。
    /// </remarks>
    /// <returns>生效后的实例，不含目前没有注册的地址。</returns>
    public Task<IReadOnlyList<ServiceInstance>> OverrideAllAsync(IEnumerable<InstanceChange> items, CancellationToken ct = default) =>
        SaveAllAsync("override", items, ct);

    /// <summary>撤销一批实例地址的长期设置，恢复为应用自己提交的值。没有设置过的地址直接跳过。</summary>
    /// <returns>恢复后的实例，不含目前没有注册的地址。</returns>
    public Task<IReadOnlyList<ServiceInstance>> RestoreAllAsync(IEnumerable<InstanceChange> items, CancellationToken ct = default) =>
        SaveAllAsync("restore", items, ct);

    /// <summary>列出长期有效的设置，包括目前没有注册的地址。</summary>
    /// <param name="namespaceId">命名空间。</param>
    /// <param name="service">服务名，省略时列出整个命名空间。</param>
    /// <param name="group">服务分组，只在指定服务名时使用。</param>
    /// <param name="ct">取消请求的令牌。</param>
    public async Task<IReadOnlyList<InstanceOverride>> ListOverridesAsync(string namespaceId = "public", string? service = null,
        string group = "DEFAULT_GROUP", CancellationToken ct = default) =>
        (await _transport.GetAsync<ItemList<InstanceOverride>>(ApiRoute.Query(ApiRoute.Instances + "/overrides",
            ("namespaceId", namespaceId), ("service", service), ("group", service is null ? null : group)), ct).ConfigureAwait(false)).Items;

    private async Task<IReadOnlyList<ServiceInstance>> SaveAllAsync(string action, IEnumerable<InstanceChange> items, CancellationToken ct) =>
        (await BatchAsync(action, items, ct).ConfigureAwait(false)).Items;

    private Task<InstanceBatchReply> BatchAsync(string action, IEnumerable<InstanceChange> items, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(items);
        var payload = new { action, items = items.Select(item => Payload(item.Key, item.Settings ?? new(), item.ExpectedState)).ToArray() };
        return _transport.SendAsync<InstanceBatchReply>(HttpMethod.Post, ApiRoute.Instances + "/batch", payload, ct);
    }

    /// <summary>读取服务的设置，没有保存过时返回缺省值。</summary>
    public Task<ServiceSettings> GetSettingsAsync(string service, string namespaceId = "public", string group = "DEFAULT_GROUP",
        CancellationToken ct = default) => _transport.GetAsync<ServiceSettings>(SettingsPath(service, namespaceId, group), ct);

    /// <summary>保存服务的设置，整体替换原有内容。需要该服务的写权限。</summary>
    public Task<ServiceSettings> SaveSettingsAsync(ServiceSettings settings, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return _transport.SendAsync<ServiceSettings>(HttpMethod.Put, ApiRoute.ServiceSettings, settings, ct);
    }

    /// <summary>移除服务的设置，恢复缺省值。实例不受影响。</summary>
    public Task ResetSettingsAsync(string service, string namespaceId = "public", string group = "DEFAULT_GROUP",
        CancellationToken ct = default) => _transport.DeleteAsync(SettingsPath(service, namespaceId, group), ct);

    private static string SettingsPath(string service, string namespaceId, string group)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(service);
        return ApiRoute.Query(ApiRoute.ServiceSettings, ("namespaceId", namespaceId), ("group", group), ("service", service));
    }

    /// <summary>查询一个指定地址的实例。缺失或已过期时返回 404。</summary>
    public Task<ServiceInstance> GetAsync(InstanceKey key, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        return _transport.GetAsync<ServiceInstance>(key.Query(), ct);
    }

    /// <summary>按完整实例键注销。传入原状态标记可避免注销已被其他操作者修改的实例。</summary>
    public Task UnregisterAsync(InstanceKey key, string? expectedState = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        return _transport.DeleteAsync(key.Query(expectedState), ct);
    }

    /// <summary>发送一次心跳。404 表示租约已不存在，调用方应按业务状态决定是否重新注册。</summary>
    /// <returns>下一次心跳的建议间隔，单位为毫秒。</returns>
    public Task<int> HeartbeatAsync(InstanceKey key, CancellationToken ct = default) =>
        RenewAsync(key, null, ct);

    internal async Task<int> RenewAsync(InstanceKey key, string? expectedState, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        key.Validate();
        var payload = new { key.NamespaceId, key.Group, key.Service, key.Zone, key.Ip, key.Port, expectedState };
        var result = await _transport.SendAsync<HeartbeatReply>(HttpMethod.Post, ApiRoute.Heartbeat, payload, ct)
            .ConfigureAwait(false);
        if (result.IntervalMs <= 0) throw new InvalidDataException("服务端返回的心跳间隔必须为正数。");
        return result.IntervalMs;
    }

    /// <summary>读取服务实例列表。默认只包含健康、启用且权重大于零的实例。</summary>
    /// <remarks>服务设置了保护阈值，且健康实例的占比低于阈值时，默认列表也包含不健康的实例，可检查 Healthy。</remarks>
    /// <param name="service">服务名。</param>
    /// <param name="namespaceId">命名空间。</param>
    /// <param name="group">服务分组。</param>
    /// <param name="zones">允许的可用区，省略时查询全部可用区。</param>
    /// <param name="availableOnly">设为 false 时也返回暂停、零权重和不健康的未过期实例。</param>
    /// <param name="ct">整个查询及故障切换共享的取消令牌。</param>
    public Task<IReadOnlyList<ServiceInstance>> DiscoverAsync(string service, string namespaceId = "public",
        string group = "DEFAULT_GROUP", IEnumerable<string>? zones = null, bool availableOnly = true,
        CancellationToken ct = default)
    {
        var areas = zones?.ToArray();
        return Overrides?.Current.Service(service, namespaceId, group, areas, availableOnly) is { } local
            ? Task.FromResult(local.Value) : FetchAsync(DiscoveryPath(service, namespaceId, group, areas, availableOnly), ct);
    }

    /// <summary>读取可用实例，断网时允许使用指定有效期内的旧快照。调用方应检查 IsStale。</summary>
    public Task<ReadResult<IReadOnlyList<ServiceInstance>>> ReadAsync(string service, string namespaceId = "public",
        string group = "DEFAULT_GROUP", IEnumerable<string>? zones = null, bool availableOnly = true,
        CancellationToken ct = default)
    {
        var areas = zones?.ToArray();
        if (Overrides?.Current.Service(service, namespaceId, group, areas, availableOnly) is { } local) return Task.FromResult(local);
        var path = DiscoveryPath(service, namespaceId, group, areas, availableOnly);
        return _transport.ReadAsync(path, () => FetchAsync(path, ct), ct);
    }

    /// <summary>首次返回全量列表，之后仅在实例、可用性或数据来源变化时返回新的全量列表。</summary>
    /// <remarks>轮询丢失连接、被限流或服务端出错时持续重试。没有有效快照时推送标有 IsStale 的空列表，避免继续路由到过期实例。</remarks>
    public async IAsyncEnumerable<ReadResult<IReadOnlyList<ServiceInstance>>> SubscribeAsync(
        string service, string namespaceId = "public", string group = "DEFAULT_GROUP",
        IEnumerable<string>? zones = null, bool availableOnly = true, TimeSpan? interval = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var delay = interval ?? TimeSpan.FromSeconds(2);
        if (delay < TimeSpan.FromMilliseconds(100) || delay.TotalMilliseconds > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(interval), "轮询间隔至少为 100 毫秒。");
        var areas = zones?.ToArray();
        var path = DiscoveryPath(service, namespaceId, group, areas, availableOnly);
        (string Tag, bool Healthy)[]? previous = null;
        var guard = new EmptyGuard(EmptyProtection);
        var stale = false;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            ReadResult<IReadOnlyList<ServiceInstance>> snapshot;
            try
            {
                snapshot = Overrides?.Current.Service(service, namespaceId, group, areas, availableOnly) ??
                    await _transport.ReadAsync(path, () => FetchAsync(path, ct), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && OrbitTransport.IsRetryable(ex))
            {
                if (!OrbitTransport.IsTransient(ex)) PreferNext();
                snapshot = new([], DateTimeOffset.MinValue, true);
            }
            if (!snapshot.IsLocal && guard.Hold(snapshot.Value) is { } kept && !snapshot.IsStale) snapshot = snapshot with { Value = kept, IsProtected = true };
            // 状态标记包含实例身份与可编辑属性。健康状态还会随时间变化，单独比较并忽略纯心跳。
            var current = snapshot.Value.Select(item => (item.StateTag, item.Healthy))
                .OrderBy(item => item.StateTag, StringComparer.Ordinal).ToArray();
            if (previous is null || stale != snapshot.IsStale || !previous.SequenceEqual(current))
            {
                previous = current;
                stale = snapshot.IsStale;
                yield return snapshot;
            }
            await Task.Delay(delay, ct).ConfigureAwait(false);
        }
    }

    /// <summary>通过 SSE 订阅实例快照。断开时报告带过期标记的空列表，重新连接成功后恢复全量快照。</summary>
    /// <remarks>可用区、授权和健康过滤与 DiscoverAsync 一致。需要有期限的离线数据时显式调用 ReadAsync。</remarks>
    public async IAsyncEnumerable<ReadResult<IReadOnlyList<ServiceInstance>>> StreamAsync(
        string service, string namespaceId = "public", string group = "DEFAULT_GROUP",
        IEnumerable<string>? zones = null, bool availableOnly = true,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var areas = zones?.ToArray();
        await foreach (var result in LocalFirst.Merge(Overrides,
            token => FollowAsync(service, namespaceId, group, areas, availableOnly, token),
            (content, live) => content.Service(service, namespaceId, group, areas, availableOnly) ?? live,
            (left, right) => left.IsStale == right.IsStale && left.IsLocal == right.IsLocal && Same(left.Value, right.Value), ct)
            .ConfigureAwait(false)) yield return result;
    }

    private static bool Same(IReadOnlyList<ServiceInstance> left, IReadOnlyList<ServiceInstance> right) =>
        left.Select(item => (item.StateTag, item.Healthy)).SequenceEqual(right.Select(item => (item.StateTag, item.Healthy)));

    private async IAsyncEnumerable<ReadResult<IReadOnlyList<ServiceInstance>>> FollowAsync(string service, string namespaceId, string group,
        string[]? areas, bool availableOnly, [EnumeratorCancellation] CancellationToken ct)
    {
        var cacheKey = DiscoveryPath(service, namespaceId, group, areas, availableOnly);
        var path = ApiRoute.Query(ApiRoute.Services + "/stream", ("namespaceId", namespaceId), ("group", group),
            ("service", service), ("zones", areas is null ? null : string.Join(",", areas)),
            ("availableOnly", availableOnly), ("incremental", true), ("appId", _appId), ("clientId", _clientId));
        var disconnected = false;
        var list = new ServiceList();
        var guard = new EmptyGuard(EmptyProtection);
        await foreach (var items in EventStream.Read(_transport, path, list.Apply, cacheKey, ct).ConfigureAwait(false))
        {
            if (items is null)
            {
                list.Reset();
                if (!disconnected) yield return new([], DateTimeOffset.MinValue, true);
                disconnected = true;
                continue;
            }
            if (items.Any(h => h.Service != service || h.NamespaceId != namespaceId || h.Group != group))
                throw new InvalidDataException("服务推送中的目标不匹配。");
            disconnected = false;
            if (guard.Hold(items) is { } kept)
            {
                yield return new(kept, DateTimeOffset.UtcNow, false) { IsProtected = true };
                continue;
            }
            // 使用 DiscoverAsync 相同的缓存地址，断线后的显式读取可使用最新收到的路由表。
            yield return await _transport.ReadAsync(cacheKey, () => Task.FromResult(items), ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 通过 SSE 订阅名称符合模式的全部服务，之后新出现的服务也会自动加入。每次返回全部服务的实例，键为服务名。
    /// </summary>
    /// <remarks>
    /// 断开时返回带过期标记的空字典，重新连接成功后恢复。没有变化的服务沿用同一个列表对象，可以用引用比较找出变化的服务。
    /// 账号只能看到获准的服务，授权变化后自动更新。不使用本地快照，需要服务端 0.0.6 或更高版本。
    /// 本地应急文件中有匹配的服务时，其余服务使用最后收到的列表，断开期间也不标记过期。
    /// </remarks>
    /// <param name="pattern">包含星号的服务名，例如 order-*。星号匹配任意长度的字符，其余字符区分大小写。</param>
    /// <param name="namespaceId">命名空间。</param>
    /// <param name="group">服务分组，不支持星号。</param>
    /// <param name="zones">允许的可用区，省略时不限。</param>
    /// <param name="availableOnly">设为 false 时也返回暂停、零权重和不健康的未过期实例。</param>
    /// <param name="ct">取消订阅的令牌。</param>
    public async IAsyncEnumerable<ReadResult<IReadOnlyDictionary<string, IReadOnlyList<ServiceInstance>>>> StreamPatternAsync(
        string pattern, string namespaceId = "public", string group = "DEFAULT_GROUP",
        IEnumerable<string>? zones = null, bool availableOnly = true,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ApiRoute.RequirePattern(pattern);
        var areas = zones?.ToArray();
        IReadOnlyDictionary<string, IReadOnlyList<ServiceInstance>> latest = new Dictionary<string, IReadOnlyList<ServiceInstance>>();
        await foreach (var result in LocalFirst.Merge(Overrides,
            token => FollowPatternAsync(pattern, namespaceId, group, areas, availableOnly, token), Combine,
            (left, right) => left.IsStale == right.IsStale && left.IsLocal == right.IsLocal && left.Value.Count == right.Value.Count &&
                left.Value.All(item => right.Value.TryGetValue(item.Key, out var other) && Same(item.Value, other)), ct)
            .ConfigureAwait(false)) yield return result;

        ReadResult<IReadOnlyDictionary<string, IReadOnlyList<ServiceInstance>>>? Combine(OverrideContent content,
            ReadResult<IReadOnlyDictionary<string, IReadOnlyList<ServiceInstance>>>? live)
        {
            if (live is { IsStale: false }) latest = live.Value;
            var locals = content.Services(pattern, namespaceId, group, areas, availableOnly);
            if (locals.Count == 0) return live;
            foreach (var (name, items) in latest) locals.TryAdd(name, items);
            return new(locals, DateTimeOffset.UtcNow, false) { IsLocal = true, IsProtected = live?.IsProtected == true };
        }
    }

    private async IAsyncEnumerable<ReadResult<IReadOnlyDictionary<string, IReadOnlyList<ServiceInstance>>>> FollowPatternAsync(
        string pattern, string namespaceId, string group, string[]? areas, bool availableOnly,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var path = ApiRoute.Query(ApiRoute.Services + "/stream", ("namespaceId", namespaceId), ("group", group),
            ("pattern", pattern), ("zones", areas is null ? null : string.Join(",", areas)),
            ("availableOnly", availableOnly), ("incremental", true), ("appId", _appId), ("clientId", _clientId));
        var disconnected = false;
        var family = new ServiceFamily(namespaceId, group);
        var guard = new EmptyGuard(EmptyProtection);
        await foreach (var state in EventStream.Read(_transport, path, family.Apply, null, ct).ConfigureAwait(false))
        {
            if (state is null)
            {
                family.Reset();
                if (!disconnected)
                    yield return new(new Dictionary<string, IReadOnlyList<ServiceInstance>>(), DateTimeOffset.MinValue, true);
                disconnected = true;
            }
            else if (state.Services is { } services)
            {
                disconnected = false;
                var (usable, kept) = guard.Hold(services);
                yield return new(usable, DateTimeOffset.UtcNow, false) { IsProtected = kept };
            }
        }
    }

    private static string DiscoveryPath(string service, string namespaceId, string group,
        IEnumerable<string>? zones, bool availableOnly)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(service);
        return ApiRoute.Query(ApiRoute.Services + "/instances", ("namespaceId", namespaceId), ("group", group),
            ("service", service), ("zones", zones is null ? null : string.Join(",", zones)),
            ("availableOnly", availableOnly));
    }

    private async Task<IReadOnlyList<ServiceInstance>> FetchAsync(string path, CancellationToken ct)
    {
        var result = await _transport.GetAsync<ItemList<ServiceInstance>>(path, ct).ConfigureAwait(false);
        return result.Items;
    }

    /// <summary>分页查询命名空间与分组内的服务名，页码从 1 开始。</summary>
    public Task<ServicePage> ListAsync(string namespaceId = "public", string group = "DEFAULT_GROUP",
        int page = 1, int pageSize = 20, CancellationToken ct = default) =>
        _transport.GetAsync<ServicePage>(ApiRoute.Query(ApiRoute.Services, ("namespaceId", namespaceId),
            ("group", group), ("page", page), ("pageSize", pageSize)), ct);
}
