using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace Orbit;

public sealed class ConfigCenter(Storage storage, TimeProvider clock)
{
    private readonly object _gate = new();
    private readonly Dictionary<ConfigKey, ConfigVersion> _current =
        storage.LoadVersions().ToDictionary(v => v.Key);
    private TaskCompletionSource _changed = NewSignal();
    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ConfigVersion Get(ConfigKey key)
    {
        lock (_gate) return _current.GetValueOrDefault(key) ?? throw new ApiError(404, "配置不存在。");
    }

    public List<ConfigVersion> Snapshot()
    {
        lock (_gate) return [.. _current.Values];
    }

    public void Write(Inputs input, bool remove)
    {
        var key = input.Config();
        var expected = input.ExpectedRevision();
        var content = remove ? null : input.Required("content");
        var bytes = Encoding.UTF8.GetBytes(content ?? "");
        if (bytes.Length > 262144) throw new ApiError(413, "单条配置不能超过 256 KiB。");
        // v1 协议用 MD5 判断内容有无变化，仅用作内容标记。
        var digest = remove ? "" : Convert.ToHexStringLower(MD5.HashData(bytes));
        var kind = Inputs.Name(input.Get("type"), "type", "text").ToLowerInvariant();
        if (kind is not ("text" or "json" or "properties" or "yaml" or "xml" or "html"))
            throw ApiError.Invalid("不支持此配置类型。");
        lock (_gate)
        {
            var prior = _current.GetValueOrDefault(key);
            if (expected.HasValue && expected != (prior?.Revision ?? 0))
                throw new ApiError(409, "配置版本已变化，请刷新后再提交。");
            if (remove && prior is null) return;
            if (!remove && prior?.Content == content && prior?.Type == kind) return;
            var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
            var revision = storage.Append(key, kind, content, now, digest);
            if (content is null) _current.Remove(key);
            else _current[key] = new(key.NamespaceId, key.Group, key.DataId, kind, content, revision, now, digest);

            var signal = _changed;
            _changed = NewSignal();
            signal.TrySetResult();
        }
    }

    private sealed record Probe(ConfigKey Key, string Digest, string Reply);

    private static Probe Parse(string row)
    {
        var f = row.Split('\x02');
        if (f.Length is not (3 or 4) || (f[2].Length != 0 &&
            (f[2].Length != 32 || !f[2].All(char.IsAsciiHexDigit))))
            throw ApiError.Invalid("Listening-Configs 记录格式不正确。");
        var tenant = f.Length == 4 ? f[3] : "";
        var key = new ConfigKey(Inputs.Name(tenant, "tenant", "public"),
            Inputs.Name(f[1], "group", Inputs.DefaultGroup), Inputs.Name(f[0], "dataId"));
        var suffix = string.IsNullOrEmpty(tenant) ? "" : "\x02" + tenant;
        return new(key, f[2], f[0] + "\x02" + f[1] + suffix + "\x01");
    }

    public async Task<string> Listen(string packet, int timeoutMs, CancellationToken token)
    {
        var rows = packet.Split('\x01', StringSplitOptions.RemoveEmptyEntries);
        if (rows.Length is < 1 or > 256) throw ApiError.Invalid("一次可监听 1 到 256 条配置。");
        var probes = rows.Select(Parse).ToArray();
        var start = Stopwatch.GetTimestamp();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            Task signal;
            lock (_gate)
            {
                // 在同一临界区检查内容并取得信号，防止读取后、等待前的变更被漏掉。
                var changed = new StringBuilder();
                foreach (var p in probes)
                {
                    var actual = _current.GetValueOrDefault(p.Key)?.Md5 ?? "";
                    if (!string.Equals(actual, p.Digest, StringComparison.OrdinalIgnoreCase))
                        changed.Append(p.Reply);
                }
                if (changed.Length != 0) return WebUtility.UrlEncode(changed.ToString());
                signal = _changed.Task;
            }
            var left = TimeSpan.FromMilliseconds(timeoutMs) - Stopwatch.GetElapsedTime(start);
            if (left <= TimeSpan.Zero) return "";
            try { await signal.WaitAsync(left, token); }
            catch (TimeoutException) { return ""; }
        }
    }
}
