using Orbit.Application.Streaming;
using Orbit.Domain.Configuration;
using Orbit.Domain.Identity;
using Orbit.Domain.Streaming;

namespace Orbit.Http.Streaming;

/// <summary>按模式监听配置的一条连接。首帧列出全部可见的键和版本，之后逐个通知新建、修改和删除。</summary>
internal sealed class ConfigFamily(string ns, string group, ConfigReader reader)
{
    private Dictionary<string, long>? _previous;

    /// <summary>挑选当前账号可以读取的配置，返回与上次推送相比的变化。失去权限的键按删除通知。</summary>
    internal IReadOnlyList<byte[]> Select(StreamSnapshot snapshot, Permissions permissions)
    {
        var current = snapshot.Members!.Where(member => permissions.Allows(Key(member.Key)))
            .ToDictionary(member => member.Key, member => member.Value.ForReader(reader), StringComparer.Ordinal);
        var previous = _previous;
        _previous = current;
        if (previous is null)
            return [EventFrame.Encode("configs", new { namespaceId = ns, group,
                items = current.Select(item => new { key = item.Key, revision = item.Value }) })];
        return
        [
            .. previous.Keys.Where(name => !current.ContainsKey(name)).Select(name => Changed(Key(name), 0)),
            .. current.Where(item => previous.GetValueOrDefault(item.Key) != item.Value).Select(item => Changed(Key(item.Key), item.Value))
        ];
    }

    private ConfigKey Key(string name) => new(ns, group, name);

    /// <summary>一个配置的版本变化，版本为零表示已经删除。</summary>
    internal static byte[] Changed(ConfigKey key, long revision) => EventFrame.Encode(StreamTarget.ConfigKind,
        new { key.NamespaceId, key.Group, key = key.Name, revision, deleted = revision == 0 });
}
