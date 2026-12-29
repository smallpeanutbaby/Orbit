using Orbit.Domain.Configuration;

namespace Orbit.Http.Configuration;

/// <summary>将读取、写入、历史和监听统一定位到同一个配置键。</summary>
internal record ConfigAddress(string? Key, string? NamespaceId = null, string? Group = null)
{
    internal ConfigKey Identity() => new(ApiInput.Namespace(NamespaceId), ApiInput.Group(Group),
        ApiInput.Name(Key, "key"));

    internal static ConfigKey FromQuery(HttpRequest request) => new ConfigAddress(
        request.Field("key"), request.Field("namespaceId"), request.Field("group")).Identity();
}
