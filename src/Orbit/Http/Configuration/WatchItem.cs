using Orbit.Application.Configuration;

namespace Orbit.Http.Configuration;

/// <summary>客户端记录的单键修订号，0 表示没有本地副本。</summary>
internal sealed record WatchItem(string? Key, long Revision = 0, string? NamespaceId = null, string? Group = null)
    : ConfigAddress(Key, NamespaceId, Group)
{
    internal Watch ToWatch() => new(Identity(), Revision);
}
