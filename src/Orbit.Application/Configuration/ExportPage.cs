using Orbit.Domain.Configuration;

namespace Orbit.Application.Configuration;

/// <summary>导出页仅包括有正文权限的稳定版。总数用于调用方判断是否还有下一页。</summary>
/// <param name="Total">符合条件的总数。</param>
/// <param name="Items">本页配置。</param>
/// <param name="Descriptions">本页配置的说明，没有说明的键不在其中。</param>
public sealed record ExportPage(long Total, List<ConfigVersion> Items, Dictionary<ConfigKey, string> Descriptions);
