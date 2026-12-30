using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Orbit.UnitTests.Support;

/// <summary>按顺序保存日志文本，用于确认降级和错误可被运维看到，且不包含配置正文。</summary>
internal sealed class LogRecorder : ILogger, ILoggerProvider
{
    internal ConcurrentQueue<string> Lines { get; } = [];

    public ILogger CreateLogger(string categoryName) => this;
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Dispose() { }

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter) => Lines.Enqueue($"{logLevel} {formatter(state, exception)} {exception}");
}
