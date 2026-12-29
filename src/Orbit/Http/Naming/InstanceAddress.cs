using System.Net;
using Orbit.Domain.Naming;

namespace Orbit.Http.Naming;

/// <summary>服务的分组和可用区分别传递。对外使用规范化的 IPv4 或 IPv6 地址。</summary>
internal record InstanceAddress(string? Service, string? Ip, int Port,
    string? NamespaceId = null, string? Group = null, string? Zone = null)
{
    internal static ServiceKey ForService(string? ns, string? group, string? service)
    {
        var name = ApiInput.Name(service, "service");
        if (name.Contains("@@")) throw Fault.Invalid("请使用独立的 group 与 service 字段。");
        return new(ApiInput.Namespace(ns), ApiInput.Group(group), name);
    }

    internal InstanceKey Identity()
    {
        var zone = ApiInput.Name(Zone, "zone", "DEFAULT");
        if (zone.Contains(',')) throw Fault.Invalid("可用区名称不能含逗号。");
        var raw = Ip?.Trim();
        if (raw is null || !IPAddress.TryParse(raw, out var ip) || (!raw.Contains(':') && raw != ip.ToString()))
            throw Fault.Invalid("请填写有效的 IPv4 或 IPv6 地址。");
        if (Port is < 1 or > 65_535) throw Fault.Invalid("port 必须在 1 到 65535 之间。");
        return new(ForService(NamespaceId, Group, Service), zone, ip.ToString(), Port);
    }

    internal static InstanceKey FromQuery(HttpRequest request)
    {
        if (!int.TryParse(request.Field("port"), out var port)) throw Fault.Invalid("缺少有效端口。");
        return new InstanceAddress(request.Field("service"), request.Field("ip"), port,
            request.Field("namespaceId"), request.Field("group"), request.Field("zone")).Identity();
    }
}
