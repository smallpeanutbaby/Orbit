using Orbit.Application.Streaming;
using Orbit.Domain.Configuration;

namespace Orbit.Application.Outage;

/// <summary>一个配置键的副本。超出内存上限时只保留修订号，不保留正文。</summary>
internal sealed class ConfigCopy(ConfigKey key)
{
    private volatile ConfigVersion? _stable;
    private volatile Candidates _canaries = Candidates.None;
    private long _lastRead;

    internal ConfigKey Key { get; } = key;

    /// <summary>数据库中的正式版修订号，用于判断正文是否需要重新读取。</summary>
    internal long Revision { get; set; }

    internal ConfigVersion? Stable { get => _stable; set => _stable = value; }

    /// <summary>更换正在灰度的候选，包含正文。</summary>
    internal void SetCanaries(ConfigRelease[] releases) => _canaries = releases.Length == 0 ? Candidates.None
        : new(CanarySet.Of(releases.Select(release => release.ToCanary())), releases);

    /// <summary>订阅使用的修订号和灰度，不含正文。</summary>
    internal StreamSnapshot Snapshot() => new([], Revision, _canaries.Rules);

    /// <summary>最近一次被客户端读取的时刻，内存不足时优先保留最近用过的配置。</summary>
    internal long LastRead { get => Interlocked.Read(ref _lastRead); set => Interlocked.Exchange(ref _lastRead, value); }

    internal bool IsCurrent => Stable?.Revision == Revision;

    // 字符串按每字符两字节计，另加对象和键的固定开销。
    internal long Bytes => 256 + 2L * ((Stable?.Content.Length ?? 0) + _canaries.Releases.Sum(release => release.Change.Content?.Length ?? 0));

    /// <summary>
    /// 按与数据库读取相同的规则选择正式版或候选版。两者分别更新，候选的基线与正式版不符时自动回到正式版。
    /// </summary>
    internal ConfigVersion? Choose(ConfigReader reader)
    {
        if (Stable is not { } stable) return null;
        var (rules, releases) = _canaries;
        return rules.Match(reader, stable.Revision) is { } canary
            ? Array.Find(releases, release => release.Id == canary.Id)!.Replace(stable) : stable;
    }

    // 规则与正文一起替换，读取时不会把一批候选的规则用在另一批正文上。
    private sealed record Candidates(CanarySet Rules, ConfigRelease[] Releases)
    {
        internal static readonly Candidates None = new(CanarySet.Empty, []);
    }
}
