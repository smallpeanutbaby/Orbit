using Orbit.Domain.Configuration;

namespace Orbit.Application.Configuration;

/// <summary>写入一批配置之前需要核对的全部状态，由同一次查询取得。</summary>
/// <param name="Versions">已经发布的正式版，没有发布或已删除的键不出现。</param>
/// <param name="Canaries">正在灰度的键。</param>
/// <param name="Quota">命名空间的配额，没有启用时为空。</param>
public sealed record ConfigState(IReadOnlyList<ConfigVersion> Versions, IReadOnlySet<ConfigKey> Canaries, ConfigQuota? Quota);
