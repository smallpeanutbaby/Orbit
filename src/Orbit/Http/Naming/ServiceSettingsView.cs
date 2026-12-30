using Orbit.Domain.Naming;

namespace Orbit.Http.Naming;

/// <summary>服务设置的响应格式，字段名与实例接口一致。</summary>
internal sealed record ServiceSettingsView(string NamespaceId, string Group, string Service, double ProtectThreshold, string Description)
{
    internal static ServiceSettingsView From(ServiceSettings item) =>
        new(item.Service.NamespaceId, item.Service.GroupName, item.Service.ServiceName, item.ProtectThreshold, item.Description);
}
