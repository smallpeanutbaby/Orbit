using Orbit.Application.Outage;

namespace Orbit.Application.Streaming;

/// <summary>数据库中断期间维持已有的长连接，并允许建立新的连接。账号版本取自内存副本，订阅目录暂停登记。</summary>
public sealed class StreamOutage(RegistryOutage registry, OutageMirror mirror)
{
    /// <summary>访问数据库，确认不可用后改用副本。没有提供副本时只访问数据库。</summary>
    internal static Task<T> Run<T>(StreamOutage? outage, Func<CancellationToken, Task<T>> database, Func<StreamOutage, T> copy, CancellationToken ct) =>
        outage is null ? database(ct) : outage.Run(database, copy, ct);

    private Task<T> Run<T>(Func<CancellationToken, Task<T>> database, Func<StreamOutage, T> copy, CancellationToken ct) =>
        registry.Run(database, _ => Task.FromResult(copy(this)), ct);

    /// <summary>副本中各账号的版本。</summary>
    internal IReadOnlyDictionary<string, string> Versions(HashSet<string> usernames) =>
        usernames.Count == 0 ? new Dictionary<string, string>() : mirror.Versions(usernames);
}
