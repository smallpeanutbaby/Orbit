using Orbit.Client.Http;

namespace Orbit.Client.Services;

/// <summary>定位一个服务实例。分组、可用区和服务名分别传入。</summary>
/// <param name="Service">业务服务名。</param>
/// <param name="Ip">业务地址。</param>
/// <param name="Port">业务端口。</param>
/// <param name="NamespaceId">命名空间。</param>
/// <param name="Group">服务分组。</param>
/// <param name="Zone">服务实例所在的可用区。</param>
public sealed record InstanceKey(string Service, string Ip, int Port,
    string NamespaceId = "public", string Group = "DEFAULT_GROUP", string Zone = "DEFAULT")
{
    internal void Validate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(Service);
        ArgumentException.ThrowIfNullOrWhiteSpace(Ip);
        ArgumentException.ThrowIfNullOrWhiteSpace(NamespaceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(Group);
        ArgumentException.ThrowIfNullOrWhiteSpace(Zone);
        if (Port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(Port));
    }

    internal string Query(string? expectedState = null) => Query(ApiRoute.Instances, ("expectedState", expectedState));

    internal string Query(string route, (string, object?) field)
    {
        Validate();
        return ApiRoute.Query(route, ("namespaceId", NamespaceId), ("group", Group),
            ("service", Service), ("zone", Zone), ("ip", Ip), ("port", Port), field);
    }
}
