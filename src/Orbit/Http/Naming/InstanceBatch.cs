using Orbit.Application.Naming;

namespace Orbit.Http.Naming;

/// <summary>批量管理实例的请求。每项的字段与单个实例的接口相同。</summary>
internal sealed record InstanceBatch(string? Action, InstanceCommand?[]? Items)
{
    internal InstanceChange[] Changes() => [.. (Items ?? throw Fault.Invalid("请提供 items。")).Select(item =>
        item is null ? throw Fault.Invalid("items 不能包含 null。") : new InstanceChange(item.Identity(), item.Patch(), item.ExpectedState))];
}
