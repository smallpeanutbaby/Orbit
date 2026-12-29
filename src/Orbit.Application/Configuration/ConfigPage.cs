using Orbit.Domain.Configuration;

namespace Orbit.Application.Configuration;

/// <summary>不包含配置正文的分页结果。</summary>
public sealed record ConfigPage(long Total, List<ConfigMetadata> Items);
