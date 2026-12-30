namespace Orbit.Domain.Common;

/// <summary>用例可预期的失败原因，交给传输层决定响应格式和状态码。</summary>
public enum Failure
{
    /// <summary>输入的格式或取值不合法。</summary>
    Invalid,

    /// <summary>目标的当前状态不再满足写入条件。</summary>
    Conflict,

    /// <summary>所请求的资源不存在或已经过期。</summary>
    Missing,

    /// <summary>内容超过允许的存储上限。</summary>
    TooLarge,

    /// <summary>无法取得当前写入权或确认外部共识，写事务必须回滚。</summary>
    Unavailable
}
