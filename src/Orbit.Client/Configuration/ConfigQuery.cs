namespace Orbit.Client.Configuration;

/// <summary>查找配置的条件，省略的条件不参与筛选。</summary>
/// <param name="NamespaceId">命名空间，默认为 public。</param>
/// <param name="Group">分组，须完全一致。</param>
/// <param name="Key">配置键包含的文字，区分大小写。</param>
/// <param name="Content">正文包含的文字，区分大小写，不能跨行。只在有读取权限的配置中查找。</param>
/// <param name="Page">从 1 开始的页码。</param>
/// <param name="PageSize">每页条数，1 到 100。</param>
public sealed record ConfigQuery(string NamespaceId = "public", string? Group = null, string? Key = null, string? Content = null,
    int Page = 1, int PageSize = 50);
