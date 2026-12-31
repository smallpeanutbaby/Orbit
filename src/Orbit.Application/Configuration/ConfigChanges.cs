using Orbit.Domain.Configuration;

namespace Orbit.Application.Configuration;

/// <summary>一次长轮询的结果。</summary>
/// <param name="Items">与调用方修订号不同的配置，超时为空。</param>
/// <param name="ChangedAt">等待期间第一次变更的提交时刻，使用单调时钟。立即返回的差异没有等待过程，为空。</param>
public sealed record ConfigChanges(Watch[] Items, long? ChangedAt = null);
