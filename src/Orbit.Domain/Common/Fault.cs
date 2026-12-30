namespace Orbit.Domain.Common;

/// <summary>把失败原因和面向调用者的说明一起传出领域层，不引入 Web 框架依赖。</summary>
public sealed class Fault(ErrorCode code, string message) : Exception(message)
{
    /// <summary>可供程序匹配的具体原因，调用者不需要解析中文提示。</summary>
    public ErrorCode Code { get; } = code;

    /// <summary>错误码所属的类别。</summary>
    public Failure Kind => Code.Kind;

    /// <summary>输入格式或取值不符合约束，且调用方只需按提示修正参数。</summary>
    public static Fault Invalid(string message) => new(ErrorCode.InvalidRequest, message);
}
