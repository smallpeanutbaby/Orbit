using Orbit.Domain.Configuration;

namespace Orbit.Application.Configuration;

/// <summary>导出页仅包括有正文权限的稳定版。总数用于调用方判断是否还有下一页。</summary>
public sealed record ExportPage(long Total, List<ConfigVersion> Items);
