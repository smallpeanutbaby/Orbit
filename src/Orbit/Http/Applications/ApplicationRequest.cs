using Orbit.Domain.Applications;

namespace Orbit.Http.Applications;

/// <summary>管理员提交的完整应用资料。并发标记仅用于比对，提交时间和新标记始终由服务端产生。</summary>
internal sealed record ApplicationRequest(string? NamespaceId, string? Code, string? Name, string? Owner,
    string? Team, string? Version, string? Description, ServiceLink[]? Services,
    ConfigLink[]? Configs, string[]? DependsOn, string[]? Accounts, string? ExpectedState)
{
    internal ManagedApplication Draft() => new(ApiInput.Namespace(NamespaceId), Code ?? "", Name?.Trim() ?? "",
        Owner?.Trim() ?? "", Team?.Trim() ?? "", Version?.Trim() ?? "", Description?.Trim() ?? "",
        Services ?? [], Configs ?? [], DependsOn ?? [], Accounts ?? []);
}
