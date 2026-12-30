using System.Threading.Channels;

namespace Orbit.Application.Streaming;

/// <summary>仅在业务事务成功提交后唤醒本机活跃主题。通知不携带正文，连续提交可合并为一次读取。</summary>
public sealed class StreamSignal
{
    private readonly Lock _gate = new();
    private readonly Dictionary<(string, string), HashSet<ChannelWriter<bool>>> _writers = [];

    /// <summary>没有订阅者时不分配任务。容量为一的信号通道不阻塞提交路径。</summary>
    public void Notify(string cluster, string ns)
    {
        lock (_gate)
        {
            if (_writers.TryGetValue((cluster, ns), out var channels))
                foreach (var writer in channels) writer.TryWrite(true);
        }
    }

    internal void Add(string cluster, string ns, ChannelWriter<bool> writer)
    {
        lock (_gate)
        {
            if (!_writers.TryGetValue((cluster, ns), out var channels))
                _writers[(cluster, ns)] = channels = [];
            channels.Add(writer);
        }
    }

    internal void Remove(string cluster, string ns, ChannelWriter<bool> writer)
    {
        lock (_gate)
        {
            var channels = _writers[(cluster, ns)];
            channels.Remove(writer);
            if (channels.Count == 0) _writers.Remove((cluster, ns));
        }
    }
}
