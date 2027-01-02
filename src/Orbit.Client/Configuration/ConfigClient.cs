using System.Runtime.CompilerServices;
using Orbit.Client.Http;
using Orbit.Client.Overrides;
using Orbit.Client.Snapshots;

namespace Orbit.Client.Configuration;

/// <summary>配置管理接口。写请求只发送一次，遇到版本冲突应重新读取并处理并发变更。</summary>
public sealed class ConfigClient
{
    private readonly OrbitTransport _transport;
    private readonly string? _clientId;
    private readonly string? _appId;
    private readonly ClientLabels _labels;

    internal ConfigClient(OrbitTransport transport, string? clientId, string? appId, ClientLabels labels)
    {
        _labels = labels;
        _transport = transport;
        _appId = appId;
        _clientId = clientId?.Trim();
        if (_clientId is not null && (_clientId.Length is 0 or > 200 || _clientId.Any(char.IsControl)))
            throw new ArgumentException("客户端标识应为 1 到 200 个非控制字符。", nameof(clientId));
    }

    internal OverrideFile? Overrides { get; set; }

    private string ReadPath(ConfigKey key) => key.Query(ApiRoute.Configs, clientId: _clientId, labels: _labels.Text);

    /// <summary>
    /// 读取当前配置。键不存在时抛出状态码为 404 的 <see cref="OrbitException"/>。
    /// 所有节点都连不上数据库时返回服务端保留的副本，此时 <see cref="ConfigSnapshot.CapturedAt"/> 不为空。
    /// </summary>
    public Task<ConfigSnapshot> GetAsync(ConfigKey key, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        return Overrides?.Current.Config(key) is { } local ? Task.FromResult(local) : FetchAsync(key, ct);
    }

    private async Task<ConfigSnapshot> FetchAsync(ConfigKey key, CancellationToken ct)
    {
        var (snapshot, capturedAt) = await _transport.GetCurrentOrCopyAsync<ConfigSnapshot>(ReadPath(key), ct).ConfigureAwait(false);
        snapshot.Verify(key);
        return snapshot with { CapturedAt = capturedAt };
    }

    /// <summary>优先读取远端。取得的是服务端副本，或远端不可用而使用本地快照时，结果标有 IsStale。</summary>
    public Task<ReadResult<ConfigSnapshot>> ReadAsync(ConfigKey key, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        return Overrides?.Current.Config(key) is { } local
            ? Task.FromResult(new ReadResult<ConfigSnapshot>(local, DateTimeOffset.UtcNow, false) { IsLocal = true })
            : _transport.ReadAsync(ReadPath(key), () => FetchAsync(key, ct), ct, snapshot => snapshot.CapturedAt);
    }

    /// <summary>发布配置并直接返回本次提交的快照，无需再次读取来推断版本。</summary>
    /// <param name="key">配置的完整定位信息。</param>
    /// <param name="content">正文，允许空字符串。</param>
    /// <param name="format">配置格式，默认为 text。</param>
    /// <param name="expectedRevision">0 表示只允许新建，正数要求版本匹配，省略则无条件写入。</param>
    /// <param name="ct">请求取消令牌，取消不撤销已经提交的版本。</param>
    public async Task<ConfigSnapshot> PutAsync(ConfigKey key, string content, string format = "text",
        long? expectedRevision = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        key.Validate();
        ArgumentNullException.ThrowIfNull(content);
        ArgumentException.ThrowIfNullOrWhiteSpace(format);
        if (expectedRevision < 0) throw new ArgumentOutOfRangeException(nameof(expectedRevision));

        // 变更可能已提交而响应丢失，先弃用本地旧值，避免未来断网时读到已删除的配置。
        _transport.Invalidate(ReadPath(key));
        var payload = new { key.NamespaceId, key.Group, key.Key, content, format, expectedRevision };
        var published = await _transport.SendAsync<ConfigSnapshot>(HttpMethod.Put, ApiRoute.Configs, payload, ct)
            .ConfigureAwait(false);
        published.Verify(key);
        if (published.Content != content) throw new InvalidDataException("发布响应的正文与提交内容不一致。");
        return published;
    }

    /// <summary>删除当前配置。传入已读取的修订号可保护新版本，版本冲突返回 409。</summary>
    public Task DeleteAsync(ConfigKey key, long? expectedRevision = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (expectedRevision < 0) throw new ArgumentOutOfRangeException(nameof(expectedRevision));
        _transport.Invalidate(ReadPath(key));
        return _transport.DeleteAsync(key.Query(ApiRoute.Configs, expectedRevision), ct);
    }

    /// <summary>一次删除同一命名空间的多个配置，最多 100 个。任何一个已被修改或删除时返回 409，全部保留。</summary>
    /// <param name="items">要删除的配置和读取到的修订号。</param>
    /// <param name="ct">请求取消令牌，取消不撤销已经提交的删除。</param>
    /// <returns>删除的数量。</returns>
    public async Task<int> DeleteAllAsync(IEnumerable<ConfigCursor> items, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        var targets = items.ToArray();
        if (targets.Length is 0 or > 100) throw new ArgumentException("每批需包含 1 到 100 个配置。", nameof(items));
        foreach (var (key, revision) in targets)
        {
            key.Validate();
            if (revision < 1) throw new ArgumentException("每个配置都需要当前修订号。", nameof(items));
            if (key.NamespaceId != targets[0].Address.NamespaceId)
                throw new ArgumentException("一批配置须属于同一个命名空间。", nameof(items));
        }
        foreach (var item in targets) _transport.Invalidate(ReadPath(item.Address));
        var body = new
        {
            targets[0].Address.NamespaceId,
            items = targets.Select(item => new { item.Address.Group, item.Address.Key, expectedRevision = item.Revision }).ToArray()
        };
        return (await _transport.SendAsync<DeleteReply>(HttpMethod.Post, ApiRoute.Configs + "/delete", body, ct)
            .ConfigureAwait(false)).Deleted;
    }

    /// <summary>按分组、键名或正文查找配置，只返回有权查看的结果。</summary>
    public Task<ConfigPage> SearchAsync(ConfigQuery query, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        return _transport.GetAsync<ConfigPage>(ApiRoute.Query(ApiRoute.Configs + "/list", ("namespaceId", query.NamespaceId),
            ("group", query.Group), ("key", query.Key), ("content", query.Content),
            ("page", query.Page), ("pageSize", query.PageSize)), ct);
    }

    /// <summary>修改配置的说明，传空字符串可移除。不产生新版本，也不会通知正在监听的应用。</summary>
    /// <returns>保存后的说明，首尾空白已去除。</returns>
    public async Task<string> DescribeAsync(ConfigKey key, string description, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(description);
        key.Validate();
        return (await _transport.SendAsync<DescriptionReply>(HttpMethod.Put, ApiRoute.Configs + "/description",
            new { key.NamespaceId, key.Group, key.Key, description }, ct).ConfigureAwait(false)).Description;
    }

    /// <summary>按服务端返回顺序列出指定键仍可读取的历史版本。</summary>
    public async Task<IReadOnlyList<ConfigSnapshot>> HistoryAsync(ConfigKey key, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        var path = key.Query(ApiRoute.Configs + "/history");
        var history = await _transport.GetAsync<ItemList<ConfigSnapshot>>(path, ct).ConfigureAwait(false);
        foreach (var item in history.Items) item.Verify(key);
        return history.Items;
    }

    /// <summary>复制已确认的稳定版本，默认仅允许新建目标。强制审批时只生成申请，调用方需检查 ApprovalId。</summary>
    public async Task<CloneResult> CloneAsync(ConfigKey source, long sourceRevision, ConfigKey target,
        long expectedRevision = 0, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);
        source.Validate();
        target.Validate();
        if (source == target) throw new ArgumentException("克隆来源和目标不能相同。", nameof(target));
        if (sourceRevision < 1) throw new ArgumentOutOfRangeException(nameof(sourceRevision));
        if (expectedRevision < 0) throw new ArgumentOutOfRangeException(nameof(expectedRevision));
        var body = new
        {
            source.NamespaceId, source.Group, source.Key, sourceRevision,
            targetNamespaceId = target.NamespaceId, targetGroup = target.Group, targetKey = target.Key, expectedRevision
        };
        // 与发布相同，先清理可能失效的目标缓存。源内容不经过客户端转发。
        _transport.Invalidate(ReadPath(target));
        var result = await _transport.SendAsync<CloneResult>(HttpMethod.Post, ApiRoute.Configs + "/clone", body, ct)
            .ConfigureAwait(false);
        if (result is not ({ Revision: > 0, ApprovalId: 0 } or { Revision: 0, ApprovalId: > 0 }))
            throw new InvalidDataException("克隆结果缺少有效的目标修订或审批编号。");
        return result;
    }

    /// <summary>管理员读取命名空间的当前配额与用量。</summary>
    public Task<ConfigQuota> GetQuotaAsync(string namespaceId = "public", CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(namespaceId);
        return _transport.GetAsync<ConfigQuota>(ApiRoute.Query(ApiRoute.Configs + "/quota",
            ("namespaceId", namespaceId)), ct);
    }

    /// <summary>管理员同时设置键数和字节数上限。零表示解除对应限制，低于已用量时返回 409。</summary>
    public Task<ConfigQuota> SetQuotaAsync(string namespaceId, long maxKeys, long maxBytes, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(namespaceId);
        const long limit = 9_007_199_254_740_991;
        if (maxKeys is < 0 or > limit) throw new ArgumentOutOfRangeException(nameof(maxKeys));
        if (maxBytes is < 0 or > limit) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        return _transport.SendAsync<ConfigQuota>(HttpMethod.Put, ApiRoute.Configs + "/quota",
            new { namespaceId, maxKeys, maxBytes }, ct);
    }

    /// <summary>等待一批配置发生变化。调用方处理完返回的变化后，使用新的修订号再次监听。</summary>
    /// <param name="items">已读取的版本，当前不存在的键传 0。</param>
    /// <param name="timeoutMs">服务端最长等待毫秒数，0 表示立即比较。客户端超时应留出传输余量。</param>
    /// <param name="ct">取消当前监听的令牌。</param>
    public async Task<IReadOnlyList<ConfigChange>> WatchAsync(IEnumerable<ConfigCursor> items,
        int timeoutMs = 30_000, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (timeoutMs is < 0 or > 30_000) throw new ArgumentOutOfRangeException(nameof(timeoutMs));
        var cursors = items.Select(cursor =>
        {
            cursor.Address.Validate();
            if (cursor.Revision < 0) throw new ArgumentException("监听版本不能为负数。", nameof(items));
            return new { cursor.Address.NamespaceId, cursor.Address.Group, cursor.Address.Key, cursor.Revision };
        }).ToArray();
        if (cursors.Length == 0) throw new ArgumentException("至少需要一个监听项。", nameof(items));
        var result = await _transport.SendAsync<WatchResult>(HttpMethod.Post, ApiRoute.Configs + "/watch",
            new { items = cursors, timeoutMs, clientId = _clientId, appId = _appId, labels = _labels.Values }, ct).ConfigureAwait(false);
        if (result.Changes.Length > 0) _transport.RequireCurrent();
        foreach (var change in result.Changes)
            await DiscardOutdatedAsync(new(change.Key, change.NamespaceId, change.Group), change.Revision)
                .ConfigureAwait(false);
        return result.Changes;
    }

    /// <summary>通过 SSE 获取单键首次状态及后续修订变化。断线自动重连，删除或尚未创建时修订号为零。</summary>
    /// <remarks>通知不含正文，使用同一客户端读取灰度或正式版本。需要断网降级时用 ReadAsync 读取，它会更新本地快照。
    /// 密码失效、无权限或协议错误会结束订阅。</remarks>
    public async IAsyncEnumerable<ConfigChange> StreamAsync(ConfigKey key,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        key.Validate();
        await foreach (var change in LocalFirst.Merge(Overrides, token => FollowAsync(key, token),
            (content, live) => content.Config(key) is { } local ? new(key.NamespaceId, key.Group, key.Key, local.Revision, false) : live,
            (left, right) => left.Revision == right.Revision, ct).ConfigureAwait(false)) yield return change;
    }

    private async IAsyncEnumerable<ConfigChange> FollowAsync(ConfigKey key, [EnumeratorCancellation] CancellationToken ct)
    {
        var path = ApiRoute.Query(ApiRoute.Configs + "/stream", ("namespaceId", key.NamespaceId),
            ("group", key.Group), ("key", key.Key), ("clientId", _clientId), ("labels", _labels.Text), ("appId", _appId));
        long? previous = null;
        await foreach (var change in EventStream.Read(_transport, path,
            (kind, data) => kind == "config" ? JsonProtocol.Decode<ConfigChange>(data) : null, ReadPath(key), ct)
            .ConfigureAwait(false))
        {
            if (change is null) continue;
            if (change.NamespaceId != key.NamespaceId || change.Group != key.Group || change.Key != key.Key ||
                change.Revision < 0 || change.Deleted != (change.Revision == 0))
                throw new InvalidDataException("配置推送中的目标或版本无效。");
            if (previous == change.Revision) continue;
            previous = change.Revision;
            await DiscardOutdatedAsync(key, change.Revision).ConfigureAwait(false);
            yield return change;
        }
    }

    /// <summary>
    /// 通过 SSE 监听键名符合模式的全部配置，之后新建的配置也会通知。每次返回一批变化，第一批列出全部已有的配置，可能为空。
    /// </summary>
    /// <remarks>
    /// 断线自动重连，重连后只返回期间发生的变化，包括已经删除的配置。通知不含正文，用 GetAsync 或 ReadAsync 读取。
    /// 账号只能看到获准读取的配置，授权收回后按删除通知。需要服务端 0.0.6 或更高版本。
    /// </remarks>
    /// <param name="pattern">包含星号的键名，例如 app-*.json。星号匹配任意长度的字符，其余字符区分大小写。</param>
    /// <param name="namespaceId">命名空间。</param>
    /// <param name="group">配置分组，不支持星号。</param>
    /// <param name="ct">取消监听的令牌。</param>
    public async IAsyncEnumerable<IReadOnlyList<ConfigChange>> StreamPatternAsync(string pattern,
        string namespaceId = "public", string group = "DEFAULT_GROUP", [EnumeratorCancellation] CancellationToken ct = default)
    {
        ApiRoute.RequirePattern(pattern);
        IReadOnlyDictionary<string, long>? known = null;
        await foreach (var current in LocalFirst.Merge(Overrides, token => FollowPatternAsync(pattern, namespaceId, group, token),
            Combine, (left, right) => left.Count == right.Count && !left.Except(right).Any(), ct).ConfigureAwait(false))
        {
            var changes = (known?.Keys.Where(key => !current.ContainsKey(key)) ?? []).Select(key => Change(key, 0))
                .Concat(current.Where(item => known?.GetValueOrDefault(item.Key) != item.Value).Select(item => Change(item.Key, item.Value))).ToList();
            var first = known is null;
            known = current;
            if (first || changes.Count > 0) yield return changes;
        }

        ConfigChange Change(string key, long revision) => new(namespaceId, group, key, revision, revision == 0);

        IReadOnlyDictionary<string, long>? Combine(OverrideContent content, IReadOnlyDictionary<string, long>? live)
        {
            var locals = content.Configs(namespaceId, group, pattern).ToList();
            if (locals.Count == 0) return live;
            var merged = new Dictionary<string, long>(live ?? new Dictionary<string, long>(), StringComparer.Ordinal);
            foreach (var local in locals) merged[local.Key] = local.Revision;
            return merged;
        }
    }

    // 每次变化后返回全部配置的修订号。
    private async IAsyncEnumerable<IReadOnlyDictionary<string, long>> FollowPatternAsync(string pattern, string namespaceId, string group,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var path = ApiRoute.Query(ApiRoute.Configs + "/stream", ("namespaceId", namespaceId), ("group", group),
            ("pattern", pattern), ("clientId", _clientId), ("labels", _labels.Text), ("appId", _appId));
        Dictionary<string, long>? known = null;
        await foreach (var change in EventStream.Read(_transport, path, Decode, null, ct).ConfigureAwait(false))
        {
            if (change is null) continue;
            var changes = change.Items.Where(item => known?.GetValueOrDefault(item.Key) != item.Revision).ToList();
            if (change.IsComplete && known is not null)
                changes.AddRange(known.Keys.Except(change.Items.Select(item => item.Key)).Select(key => new ConfigRevision(key, 0)));
            if (known is not null && changes.Count == 0) continue;
            // 已经返回的集合不再修改。
            known = known is null ? new(StringComparer.Ordinal) : new(known, StringComparer.Ordinal);
            foreach (var item in changes)
            {
                if (item.Revision == 0) known.Remove(item.Key);
                else known[item.Key] = item.Revision;
                await DiscardOutdatedAsync(new(item.Key, namespaceId, group), item.Revision).ConfigureAwait(false);
            }
            yield return known;
        }

        Revisions? Decode(string kind, byte[] data)
        {
            var (source, items, complete) = kind switch
            {
                "configs" when JsonProtocol.Decode<RevisionList>(data) is var list =>
                    ((list.NamespaceId, list.Group), list.Items, true),
                "config" when JsonProtocol.Decode<ConfigChange>(data) is var one =>
                    ((one.NamespaceId, one.Group), [new ConfigRevision(one.Key, one.Revision)], false),
                _ => default
            };
            if (items is null) return null;
            if (source != (namespaceId, group) || items.Any(item => item.Revision < 0 || complete && item.Revision == 0))
                throw new InvalidDataException("配置推送中的目标或版本无效。");
            return new(items, complete);
        }
    }

    private sealed record ConfigRevision(string Key, long Revision);

    private sealed record RevisionList(string NamespaceId, string Group, ConfigRevision[] Items);

    // 完整列表之外的已知配置已经删除。单个变化不影响其他配置。
    private sealed record Revisions(ConfigRevision[] Items, bool IsComplete);

    // 首次通知只是报告当前版本。本地副本已是该版本时继续用于断网降级，删除时修订号为零，必然作废。
    private Task DiscardOutdatedAsync(ConfigKey key, long revision) =>
        _transport.InvalidateUnlessAsync<ConfigSnapshot>(ReadPath(key), snapshot => snapshot.Revision == revision);
}
