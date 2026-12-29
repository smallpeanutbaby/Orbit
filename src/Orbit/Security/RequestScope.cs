namespace Orbit.Security;

/// <summary>供协议适配器读取本次请求已经确定的操作范围。</summary>
public static class RequestScope
{
    /// <summary>取得中间件解析的目标集群与角色，仅在受保护的路由内使用。</summary>
    public static UserScope Scope(this HttpRequest request) =>
        (UserScope)request.HttpContext.Items[typeof(UserScope)]!;
}
