using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace ConsiderItDone.Queue.Tests;

/// <summary>Keeps every line the queue logs, with the exception where one is logged along.</summary>
internal sealed class Said : ILoggerProvider
{
    public ConcurrentQueue<string> Lines { get; } = new();

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

    public void Dispose()
    {
    }

    private sealed class Logger(Said said, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            said.Lines.Enqueue($"{category}: {formatter(state, exception)}{(exception is null ? "" : $" {exception}")}");
    }
}
