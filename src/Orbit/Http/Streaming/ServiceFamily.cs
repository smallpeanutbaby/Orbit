using Orbit.Application.Streaming;
using Orbit.Domain.Identity;
using Orbit.Domain.Naming;

namespace Orbit.Http.Streaming;

/// <summary>按模式订阅服务的一条连接。分别推送每个可见服务的变化，匹配的服务增加或减少时再推送名称列表。</summary>
internal sealed class ServiceFamily(string ns, string group, ServiceFrames frames)
{
    private Dictionary<string, ServiceView>? _previous;

    /// <summary>挑选当前账号可以看到的服务，返回与上次推送相比的变化。</summary>
    internal IReadOnlyList<byte[]> Select(StreamSnapshot snapshot, Permissions permissions)
    {
        var members = snapshot.Members!;
        var current = new Dictionary<string, ServiceView>(members.Count, StringComparer.Ordinal);
        var changes = new List<byte[]>();
        foreach (var (name, member) in members)
        {
            if (!permissions.Allows(new ServiceKey(ns, group, name))) continue;
            var view = current[name] = member.View(frames.Filter);
            var before = _previous?.GetValueOrDefault(name);
            if (!ReferenceEquals(before, view) && frames.Next(name, view, before) is { } frame) changes.Add(frame);
        }
        // 名称列表放在最后，客户端收到它时，其中每个服务的实例都已经到达。
        if (_previous is null || current.Count != _previous.Count || current.Keys.Any(name => !_previous.ContainsKey(name)))
            changes.Add(current.Count == members.Count
                ? EventFrame.Share(members, "services", all => new { names = all.Keys })
                : EventFrame.Encode("services", new { names = current.Keys }));
        _previous = current;
        return changes;
    }
}
