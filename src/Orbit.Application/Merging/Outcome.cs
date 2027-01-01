using System.Runtime.ExceptionServices;
using Orbit.Domain.Common;

namespace Orbit.Application.Merging;

/// <summary>合并执行中一次调用的结果。业务错误只属于这次调用，不影响同一事务中的其他调用。</summary>
public readonly record struct Outcome<T>(T? Value, Fault? Error)
{
    /// <summary>取出结果，有业务错误时抛出。</summary>
    internal T? Get()
    {
        if (Error is not null) ExceptionDispatchInfo.Throw(Error);
        return Value;
    }
}
