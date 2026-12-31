using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Orbit.Client.Http;

namespace Orbit.Client.Snapshots;

/// <summary>按集群、凭据和完整查询隔离加密快照。只允许临时网络故障触发降级。</summary>
internal sealed class SnapshotStore
{
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int HeaderSize = NonceSize + TagSize;
    private readonly SnapshotOptions _options;
    private readonly byte[] _scope;
    // 失效与最终重命名共享极短的临界区，防止变更前发起的慢请求重新写回已作废快照。
    private readonly Lock _gate = new();
    private long _generation;
    private volatile bool _disabled;

    internal SnapshotStore(SnapshotOptions options, string cluster, string? password)
    {
        _options = options;
        _scope = HMACSHA256.HashData(options.Secret, JsonProtocol.Encode(new { cluster, password }));
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(options.Folder);
        else Directory.CreateDirectory(options.Folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    // 文件名不包含配置键或业务地址，同时作为认证附加数据，阻止跨键交换文件。
    private byte[] Address(string path) => HMACSHA256.HashData(_scope, JsonProtocol.Encode(path));
    private string FileName(byte[] address) => Path.Combine(_options.Folder, Convert.ToHexStringLower(address) + ".orbit");

    internal void Invalidate(string path)
    {
        lock (_gate)
        {
            _generation++;
            try { File.Delete(FileName(Address(path))); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 文件无法删除时本客户端禁用降级，远端写操作仍可继续。
                _disabled = true;
            }
        }
    }

    /// <summary>本地副本仍符合最新通知时保留，否则作废。不接受取消，避免中断后留下已知的旧值。</summary>
    internal async Task InvalidateUnlessAsync<T>(string path, Func<T, bool> isCurrent)
    {
        // 先提升代次，使通知到达前发起的慢请求不能用更旧的结果覆盖保留的副本。
        lock (_gate) _generation++;
        var cached = await LoadAsync<T>(Address(path), CancellationToken.None).ConfigureAwait(false);
        if (cached is null || !isCurrent(cached.Value)) Invalidate(path);
    }

    internal async Task<ReadResult<T>> ReadAsync<T>(string path, Func<Task<T>> fetch, CancellationToken ct,
        Func<T, DateTimeOffset?>? capturedAt = null)
    {
        var address = Address(path);
        var generation = Interlocked.Read(ref _generation);
        T value;
        try
        {
            value = await fetch().ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && OrbitTransport.IsTransient(ex))
        {
            var cached = await LoadAsync<T>(address, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (_disabled || cached is null || Interlocked.Read(ref _generation) != generation) throw;
            return cached;
        }
        catch (OrbitException ex) when ((int?)ex.StatusCode is 401 or 403 or 404)
        {
            Invalidate(path);
            throw;
        }

        if (capturedAt?.Invoke(value) is { } time)
        {
            // 服务端的副本不写入本地，以免覆盖更新的快照。应用设定的最长有效期同样适用。
            if (_options.Clock.GetUtcNow() - time < _options.MaxAge) return new(value, time, true);
            throw new OrbitException(HttpStatusCode.ServiceUnavailable, "storage_unavailable", "服务端副本已超过本地设定的有效期。");
        }

        var snapshot = new ReadResult<T>(value, _options.Clock.GetUtcNow(), false);
        if (_disabled) return snapshot;
        try { await SaveAsync(address, snapshot, generation, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 缓存磁盘故障不应把已经成功的网络读取报告成远端失败。
            _disabled = true;
            Invalidate(path);
        }
        return snapshot;
    }

    private async Task SaveAsync<T>(byte[] address, ReadResult<T> snapshot, long generation, CancellationToken ct)
    {
        var plain = JsonProtocol.Encode(snapshot);
        var data = new byte[HeaderSize + plain.Length];
        try
        {
            using var cipher = new AesGcm(_options.Secret, TagSize);
            var nonce = data.AsSpan(0, NonceSize);
            RandomNumberGenerator.Fill(nonce);
            cipher.Encrypt(nonce, plain, data.AsSpan(HeaderSize), data.AsSpan(NonceSize, TagSize), address);
        }
        finally { CryptographicOperations.ZeroMemory(plain); }

        var destination = FileName(address);
        var temporary = destination + "." + Guid.NewGuid().ToString("N");
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        // 使用同一文件系统上的原子替换，取消或进程中断不会留下半份可读快照。
        try
        {
            await using (var stream = new FileStream(temporary, options))
                await stream.WriteAsync(data, ct).ConfigureAwait(false);
            lock (_gate)
            {
                if (!_disabled && generation == _generation) File.Move(temporary, destination, overwrite: true);
            }
        }
        finally { File.Delete(temporary); }
    }

    private async Task<ReadResult<T>?> LoadAsync<T>(byte[] address, CancellationToken ct)
    {
        try
        {
            var data = await File.ReadAllBytesAsync(FileName(address), ct).ConfigureAwait(false);
            if (data.Length <= HeaderSize) return null;
            using var cipher = new AesGcm(_options.Secret, TagSize);
            var plain = new byte[data.Length - HeaderSize];
            try
            {
                cipher.Decrypt(data.AsSpan(0, NonceSize), data.AsSpan(HeaderSize),
                    data.AsSpan(NonceSize, TagSize), plain, address);
                var result = JsonProtocol.Decode<ReadResult<T>>(plain);
                var age = _options.Clock.GetUtcNow() - result.CapturedAt;
                return age >= TimeSpan.Zero && age < _options.MaxAge ? result with { IsStale = true } : null;
            }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        // 本地无可用数据时保留远端异常。用户取消必须向上传播。
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or JsonException) { return null; }
    }
}
