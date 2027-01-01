using Orbit.Domain.Identity;

namespace Orbit.Application.Configuration;

/// <summary>先按授权、命名空间、分组和关键字限定可见范围，再计算总数及页内数据。</summary>
/// <param name="NamespaceId">命名空间。</param>
/// <param name="Permissions">调用方的授权。</param>
/// <param name="Group">分组，省略时不限。</param>
/// <param name="Key">配置键包含的文字。</param>
/// <param name="Deleted">列出已删除的配置。</param>
/// <param name="Page">从 1 开始的页码。</param>
/// <param name="PageSize">每页条数。</param>
/// <param name="Content">正文包含的文字。指定后只在有读取权限的配置中查找。</param>
public sealed record ConfigFilter(string NamespaceId, Permissions Permissions, string? Group, string? Key,
    bool Deleted, int Page, int PageSize, string? Content = null);
