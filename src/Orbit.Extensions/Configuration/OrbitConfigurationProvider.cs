using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Orbit.Client;
using Orbit.Client.Configuration;

namespace Orbit.Extensions.Configuration;

/// <summary>启动时同步读取一次，之后通过 SSE 更新。任何运行期故障都保留最后一份有效配置。</summary>
internal sealed class OrbitConfigurationProvider(OrbitConfigurationSource source) : ConfigurationProvider, IDisposable
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);
    // 应用主动重载和推送更新可能同时发生，读取与替换须作为一个整体。
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    // 最近处理过的修订号，0 表示配置不存在。灰度撤销后会变小，只能比较是否相等。
    private long _revision;
    private Task? _watch;
    private volatile Candidate? _candidate;
    private bool _rejected;

    /// <summary>必需配置无法读取时抛出异常以终止启动。重复调用只重新读取，不会增加订阅。</summary>
    public override void Load()
    {
        // 配置接口是同步的。在线程池中等待，避免阻塞调用方的同步上下文。
        Task.Run(() => LoadAsync(_stop.Token)).GetAwaiter().GetResult();
        _watch ??= Task.Run(() => WatchAsync(_stop.Token));
    }

    private async Task LoadAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var result = await source.Client.Configs.ReadAsync(source.Key, ct).ConfigureAwait(false);
            if (result.IsStale)
                source.Logger.LogWarning("Orbit 不可用，配置 {Key} 使用 {CapturedAt:O} 的副本", source.Key, result.CapturedAt);
            Apply(result.Value);
        }
        catch (Exception ex) when (source.Optional && IsMissing(ex))
        {
            Clear();
        }
        catch (Exception ex) when (source.Optional && IsOutage(ex))
        {
            source.Logger.LogWarning("暂时无法读取可选配置 {Key}，恢复后自动生效，错误类型 {Error}", source.Key, ex.GetType().Name);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            throw new InvalidOperationException(IsMissing(ex)
                ? $"Orbit 中不存在必需配置 {source.Key}。" : $"无法读取 Orbit 配置 {source.Key}。", ex);
        }
        finally { _gate.Release(); }
    }

    private async Task WatchAsync(CancellationToken ct)
    {
        if (source.Probe is { } probe) probe.Applied += () => _ = RetryAsync(ct);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                // SDK 负责断线重连。首帧总会触发一次读取，补上启动读取与订阅建立之间的变更。
                await foreach (var _ in source.Client.Configs.StreamAsync(source.Key, ct).ConfigureAwait(false))
                    if (await RefreshAsync(retry: false, ct).ConfigureAwait(false)) NotifyChanged();
            }
            catch (Exception) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                // 权限撤销或协议错误会结束订阅，读取失败也从这里重试。响应详情不写入日志。
                source.Logger.LogWarning("配置 {Key} 的更新中断，保留当前值并稍后重试，错误类型 {Error}，状态码 {Status}，错误码 {Code}",
                    source.Key, ex.GetType().Name, (int?)(ex as HttpRequestException)?.StatusCode,
                    (ex as OrbitException)?.Code);
            }
            await Task.Delay(RetryDelay, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    // 选项可能同时依赖两项配置，例如下限和上限。先到的一项校验失败时，等另一项生效后再试一次。
    private async Task RetryAsync(CancellationToken ct)
    {
        try
        {
            if (await RefreshAsync(retry: true, ct).ConfigureAwait(false)) NotifyChanged();
        }
        catch (Exception) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            source.Logger.LogWarning("重试配置 {Key} 失败，保留当前值，错误类型 {Error}", source.Key, ex.GetType().Name);
        }
    }

    /// <summary>以读取结果为准更新配置，返回应用是否需要重新加载。</summary>
    /// <param name="retry">只重新判断上次被拒绝的修订号，没有时不发送请求。</param>
    /// <param name="ct">配置源释放时取消。</param>
    private async Task<bool> RefreshAsync(bool retry, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // 必须在持有锁时判断。两项配置同时发布时，另一项可能在本项校验期间生效。
            if (retry && !_rejected) return false;
            // 收到通知时 SDK 可能已作废本地快照。修订号没有变化也要读取，才能为下次启动留下最新快照。
            var result = await source.Client.Configs.ReadAsync(source.Key, ct).ConfigureAwait(false);
            // 故障期间的副本可能比正在使用的值更旧，保留当前值，恢复后重新读取。
            if (result.IsStale && _revision != 0) throw new TimeoutException("暂时只能读到旧副本。");
            var current = result.Value;
            if (current.Revision == _revision && !retry) return false;
            _rejected = false;
            try { Apply(current); }
            catch (FormatException ex)
            {
                // 记为已处理，等待下一次发布或其他配置变化。
                (_revision, _rejected) = (current.Revision, true);
                source.Logger.LogError("忽略配置 {Key} 的修订号 {Revision}，保留当前值。{Reason}",
                    source.Key, current.Revision, ex.Message);
                return false;
            }
            if (result.IsLocal) source.Logger.LogWarning("配置 {Key} 改用本地应急文件中的内容", source.Key);
            else source.Logger.LogInformation("配置 {Key} 已更新到修订号 {Revision}", source.Key, current.Revision);
            return true;
        }
        catch (Exception ex) when (IsMissing(ex))
        {
            if (_revision == 0 && !retry) return false;
            _rejected = false;
            if (source.Optional)
            {
                try { Check(Empty()); }
                catch (FormatException error)
                {
                    (_revision, _rejected) = (0, true);
                    source.Logger.LogError("可选配置 {Key} 已删除，保留当前值。{Reason}", source.Key, error.Message);
                    return false;
                }
                Clear();
                source.Logger.LogInformation("可选配置 {Key} 已删除", source.Key);
                return true;
            }
            // 误删必需配置不应让运行中的应用回到缺省值。重新创建后修订号不同，会正常生效。
            _revision = 0;
            source.Logger.LogWarning("必需配置 {Key} 已被删除，保留当前值", source.Key);
            return false;
        }
        finally { _gate.Release(); }
    }

    private void Apply(ConfigSnapshot snapshot)
    {
        var values = ConfigParser.Parse(snapshot, source.Section);
        Check(values);
        (Data, _revision) = (values, snapshot.Revision);
    }

    /// <summary>生效前先用新值试算应用的选项。数字写成文字这类错误，生效后会让每次读取选项都抛出异常。</summary>
    /// <exception cref="FormatException">新值会让原本可用的选项失效。异常信息只包含键名，不包含值。</exception>
    private void Check(IDictionary<string, string?> values)
    {
        if (source.Probe is not { } probe) return;
        IReadOnlySet<string> broken;
        _candidate = new(values);
        try { broken = probe.FindBroken(); }
        finally { _candidate = null; }
        if (broken.Count == 0) return;
        // 现有配置下就无法创建的选项与这次发布无关。
        var affected = broken.Except(probe.FindBroken()).ToArray();
        if (affected.Length == 0) return;
        var changed = values.Where(item => !Data.TryGetValue(item.Key, out var old) || old != item.Value).Select(item => item.Key)
            .Concat(Data.Keys.Where(key => !values.ContainsKey(key))).Order(StringComparer.OrdinalIgnoreCase).Take(5);
        throw new FormatException($"新值无法用于选项 {string.Join("、", affected)}，请检查类型和取值范围，有变化的键包括 {string.Join("、", changed)}。");
    }

    // 只有试算线程读到候选值，其他请求继续使用当前配置。
    private Candidate? Visible => _candidate is { } candidate && candidate.IsCurrentThread ? candidate : null;

    public override bool TryGet(string key, out string? value) =>
        Visible is { } candidate ? candidate.TryGet(key, out value) : base.TryGet(key, out value);

    public override IEnumerable<string> GetChildKeys(IEnumerable<string> earlierKeys, string? parentPath) =>
        Visible is { } candidate ? candidate.GetChildKeys(earlierKeys, parentPath) : base.GetChildKeys(earlierKeys, parentPath);

    private void Clear()
    {
        Data = Empty();
        _revision = 0;
    }

    private static Dictionary<string, string?> Empty() => new(StringComparer.OrdinalIgnoreCase);

    // 回调会执行应用代码，例如选项校验。异常不能中断订阅，调用时也不能持有锁。
    private void NotifyChanged()
    {
        try { OnReload(); }
        catch (Exception ex)
        {
            source.Logger.LogError(ex, "应用处理配置 {Key} 的变更时出错", source.Key);
        }
        source.Probe?.NotifyApplied();
    }

    private static bool IsMissing(Exception error) => error is OrbitException { StatusCode: HttpStatusCode.NotFound };

    private static bool IsOutage(Exception error) => error is OrbitException reply
        ? (int?)reply.StatusCode >= 500
        : error is HttpRequestException or OperationCanceledException or TimeoutException;

    /// <summary>停止订阅，不等待后台任务结束。</summary>
    public void Dispose() => _stop.Cancel();

    private sealed class Candidate : ConfigurationProvider
    {
        private readonly int _thread = Environment.CurrentManagedThreadId;

        internal Candidate(IDictionary<string, string?> values) => Data = values;

        internal bool IsCurrentThread => _thread == Environment.CurrentManagedThreadId;
    }
}
