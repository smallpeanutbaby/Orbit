namespace Orbit.Client.Snapshots;

/// <summary>来自远端或最后一次成功读取的结果。写操作和续约从不使用离线数据。</summary>
/// <typeparam name="T">配置或实例集合。</typeparam>
/// <param name="Value">读取到的业务值。</param>
/// <param name="CapturedAt">从远端成功获取该数据的时间，离线重读不会更新此时间。使用服务端副本时为副本的核对时间。</param>
/// <param name="IsStale">为 true 表示网络或服务端数据库故障时使用的旧数据，可能与当前服务端不同。</param>
public sealed record ReadResult<T>(T Value, DateTimeOffset CapturedAt, bool IsStale)
{
    /// <summary>为 true 表示推空保护生效。注册中心返回了空的实例列表，这里是变空之前的最后一份。</summary>
    public bool IsProtected { get; init; }

    /// <summary>为 true 表示内容来自本地应急文件，没有访问 Orbit。</summary>
    public bool IsLocal { get; init; }
}
