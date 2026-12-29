using Orbit.Client.Http;
using Orbit.Client.Snapshots;

namespace Orbit.Client.Configuration;

/// <summary>配置管理接口。写请求只发送一次，遇到版本冲突应重新读取并处理并发变更。</summary>
public sealed class ConfigClient
{
    private readonly OrbitTransport _transport;
    private readonly string? _clientId;

    internal ConfigClient(OrbitTransport transport, string? clientId)
    {
        _transport = transport;
        _clientId = clientId?.Trim();
        if (_clientId is not null && (_clientId.Length is 0 or > 200 || _clientId.Any(char.IsControl)))
            throw new ArgumentException("客户端标识应为 1 到 200 个非控制字符。", nameof(clientId));
    }

    private string ReadPath(ConfigKey key) => key.Query(ApiRoute.Configs, clientId: _clientId);

    /// <summary>读取当前配置。键不存在时抛出状态码为 404 的 <see cref="OrbitException"/>。</summary>
    public async Task<ConfigSnapshot> GetAsync(ConfigKey key, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        var snapshot = await _transport.GetAsync<ConfigSnapshot>(ReadPath(key), ct).ConfigureAwait(false);
        snapshot.Verify(key);
        return snapshot;
    }

    /// <summary>优先读取远端。已启用本地快照且远端暂时不可用时，返回标有 IsStale 的旧版本。</summary>
    public Task<ReadResult<ConfigSnapshot>> ReadAsync(ConfigKey key, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        return _transport.ReadAsync(ReadPath(key), () => GetAsync(key, ct), ct);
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

    /// <summary>按服务端返回顺序列出指定键仍可读取的历史版本。</summary>
    public async Task<IReadOnlyList<ConfigSnapshot>> HistoryAsync(ConfigKey key, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        var path = key.Query(ApiRoute.Configs + "/history");
        var history = await _transport.GetAsync<ItemList<ConfigSnapshot>>(path, ct).ConfigureAwait(false);
        foreach (var item in history.Items) item.Verify(key);
        return history.Items;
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
            new { items = cursors, timeoutMs, clientId = _clientId }, ct).ConfigureAwait(false);
        foreach (var change in result.Changes)
            _transport.Invalidate(ReadPath(new(change.Key, change.NamespaceId, change.Group)));
        return result.Changes;
    }
}
