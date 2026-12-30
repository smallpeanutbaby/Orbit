using Microsoft.Extensions.Logging;

namespace Orbit.Extensions;

/// <summary>暂存日志系统就绪前的记录，接入后按顺序补写。避免启动阶段的降级和错误无声消失。</summary>
internal sealed class DeferredLogger : ILogger
{
    private const int Capacity = 100;
    private readonly Lock _gate = new();
    private readonly List<Action<ILogger>> _pending = [];
    private ILogger? _target;

    internal void Attach(ILogger target)
    {
        lock (_gate)
        {
            _target = target;
            foreach (var write in _pending) write(target);
            _pending.Clear();
        }
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        ILogger? target;
        lock (_gate)
        {
            target = _target;
            if (target is null && _pending.Count < Capacity)
                _pending.Add(logger => logger.Log(logLevel, eventId, state, exception, formatter));
        }
        target?.Log(logLevel, eventId, state, exception, formatter);
    }
}
