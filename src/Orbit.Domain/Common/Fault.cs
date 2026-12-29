namespace Orbit.Domain.Common;

/// <summary>把失败原因和面向调用者的说明一起传出领域层，不引入 Web 框架依赖。</summary>
public sealed class Fault(Failure kind, string message) : Exception(message)
{
    /// <summary>可供上层匹配的错误类别，调用者不需要解析中文提示。</summary>
    public Failure Kind { get; } = kind;

    /// <summary>输入格式或取值不符合业务约束。</summary>
    public static Fault Invalid(string message) => new(Failure.Invalid, message);

    /// <summary>目标不存在或已过期。</summary>
    public static Fault Missing(string message) => new(Failure.Missing, message);

    /// <summary>输入有效，但与数据库中的当前状态发生冲突。</summary>
    public static Fault Conflict(string message) => new(Failure.Conflict, message);
}
