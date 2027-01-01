using System.Collections.Concurrent;
using System.Diagnostics;
using Orbit.Domain.Streaming;

namespace Orbit.Application.Operations;

/// <summary>节点内的运行信号。所有维度由程序或部署配置固定，避免将请求参数、配置内容或令牌放入指标。</summary>
public sealed class RuntimeMetrics
{
    /// <summary>可由 OpenTelemetry 监听的业务活动源，数据库活动继承当前 HTTP 跟踪上下文。</summary>
    public static ActivitySource Activities { get; } = new("Orbit");

    private readonly ConcurrentDictionary<string, long> _counts = new();
    private readonly ConcurrentDictionary<string, string> _alerts = new();

    /// <summary>从客户端发起长轮询到结束的时间，包含正常等待。</summary>
    public DurationHistogram Watch { get; } = new();

    /// <summary>数据库事务的端到端时长，包含连接与锁等待。</summary>
    public DurationHistogram Database { get; } = new();

    /// <summary>驱动打开连接的耗时。此值包含连接池等待和必要的建连耗时。</summary>
    public DurationHistogram Connect { get; } = new();

    /// <summary>配置变更的推送情况，包含推送连接和长轮询。</summary>
    public PushMetrics ConfigPush { get; } = new();

    /// <summary>服务实例变化的推送情况。</summary>
    public PushMetrics ServicePush { get; } = new();

    /// <summary>按订阅目标的类型选择统计对象。</summary>
    public PushMetrics Push(string kind) => kind == StreamTarget.ConfigKind ? ConfigPush : ServicePush;

    /// <summary>统计一次固定名称的事件。</summary>
    public void Count(string name) => _counts.AddOrUpdate(name, 1, (_, n) => n + 1);

    /// <summary>未发生的事件读作零，便于第一次抓取就能建立基线。</summary>
    public long Total(string name) => _counts.GetValueOrDefault(name);

    /// <summary>同一故障只展示一条，下一次成功立即清除。</summary>
    public void Alert(string key, string? message)
    {
        if (message is null) _alerts.TryRemove(key, out _);
        else _alerts[key] = message;
    }

    /// <summary>只包含当前节点仍未恢复的故障。</summary>
    public KeyValuePair<string, string>[] Alerts => _alerts.ToArray();
}
