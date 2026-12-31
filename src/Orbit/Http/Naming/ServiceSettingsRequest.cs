using Orbit.Domain.Naming;

namespace Orbit.Http.Naming;

/// <summary>保存服务设置的请求，整体替换原有设置。</summary>
internal sealed record ServiceSettingsRequest(string? Service, double? ProtectThreshold, string? NamespaceId = null,
    string? Group = null, string? Description = null)
{
    internal ServiceSettings ToSettings() => ServiceSettings.Create(InstanceAddress.ForService(NamespaceId, Group, Service),
        ProtectThreshold ?? throw Fault.Invalid("请提供 protectThreshold。"), Description);
}
