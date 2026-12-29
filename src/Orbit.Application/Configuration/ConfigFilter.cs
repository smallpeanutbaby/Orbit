using Orbit.Domain.Identity;

namespace Orbit.Application.Configuration;

/// <summary>先按授权、命名空间、分组和关键字限定可见范围，再计算总数及页内数据。</summary>
public sealed record ConfigFilter(string NamespaceId, Permissions Permissions, string? Group, string? Key,
    bool Deleted, int Page, int PageSize);
