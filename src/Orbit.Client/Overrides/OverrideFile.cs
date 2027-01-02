namespace Orbit.Client.Overrides;

/// <summary>
/// 本地应急文件。Orbit 不可用或内容有误时，由运维在文件中写入服务地址和配置，把 enabled 改为 true，
/// 约一秒后应用改用文件中的内容，改回 false 后恢复。文件中没有列出的服务和配置不受影响。
/// </summary>
/// <remarks>
/// 适用于读取、查询和订阅。写入、注册、长轮询和管理接口仍然访问 Orbit。文件可以预先放好，也可以在需要时创建。格式见客户端指南。
/// </remarks>
public sealed class OverrideFile
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);
    private const int MaxSize = 16 * 1024 * 1024;
    private readonly Lock _gate = new();
    private volatile OverrideContent _content = OverrideContent.None;
    private byte[]? _accepted;
    // 上一次检查时读到的新内容。文件可能正在写入，连续两次相同才认定它确实无效或已经删除。
    private (byte[]? Data, bool Seen) _suspect;
    private byte[]? _rejected;
    private long _checkedAt;

    /// <summary>文件不存在表示没有开启，之后出现时自动读取。</summary>
    /// <param name="path">JSON 文件的路径，进程需要有读取权限。</param>
    /// <exception cref="InvalidDataException">文件已经存在，但内容无效。</exception>
    public OverrideFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        Path = System.IO.Path.GetFullPath(path);
        _accepted = Load();
        if (_accepted is not null) _content = OverrideContent.Parse(_accepted);
        _checkedAt = Environment.TickCount64;
    }

    /// <summary>文件的完整路径。</summary>
    public string Path { get; }

    /// <summary>开关或内容变化，以及新内容无法使用时调用，适合写入日志。不应抛出异常。</summary>
    public Action<OverrideState>? Changed { get; init; }

    /// <summary>当前的状态。</summary>
    public OverrideState State => Describe(Current, null);

    /// <summary>当前生效的内容，最多每秒检查一次文件。</summary>
    internal OverrideContent Current
    {
        get
        {
            if (Environment.TickCount64 - Interlocked.Read(ref _checkedAt) < Interval.TotalMilliseconds || !_gate.TryEnter()) return _content;
            OverrideState? state;
            try
            {
                Interlocked.Exchange(ref _checkedAt, Environment.TickCount64);
                state = Check();
            }
            finally { _gate.Exit(); }
            if (state is not null) Changed?.Invoke(state);
            return _content;
        }
    }

    /// <summary>等到内容与 known 不同。</summary>
    internal async Task WaitAsync(OverrideContent known, CancellationToken ct)
    {
        while (Current == known) await Task.Delay(Interval, ct).ConfigureAwait(false);
    }

    private OverrideState? Check()
    {
        byte[]? data = null;
        Exception? error = null;
        try { data = Load(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { error = ex; }
        if (error is null && Same(data, _accepted))
        {
            (_suspect, _rejected) = (default, null);
            return null;
        }
        OverrideContent? content = null;
        if (error is null)
            try { content = data is null ? OverrideContent.None : OverrideContent.Parse(data); }
            catch (InvalidDataException ex) { error = ex; }
        if (data is null || error is not null)
        {
            var settled = _suspect.Seen && Same(_suspect.Data, data);
            _suspect = (data, true);
            if (!settled) return null;
        }
        if (error is not null)
        {
            // 同样的错误只报告一次。
            if (_rejected is not null && Same(_rejected, data ?? [])) return null;
            _rejected = data ?? [];
            return Describe(_content, error);
        }
        var previous = _content;
        (_accepted, _suspect, _rejected) = (data, default, null);
        if (!previous.Active && !content!.Active) return null;
        _content = content!;
        return Describe(_content, null);
    }

    private static OverrideState Describe(OverrideContent content, Exception? error) =>
        new(content.Active, content.ServiceCount, content.ConfigCount, error);

    private static bool Same(byte[]? left, byte[]? right) =>
        left is null ? right is null : right is not null && left.AsSpan().SequenceEqual(right);

    private byte[]? Load()
    {
        try
        {
            if (new FileInfo(Path) is { Exists: true, Length: > MaxSize }) throw new InvalidDataException("本地应急文件不能超过 16 MiB。");
            return File.ReadAllBytes(Path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }
}
