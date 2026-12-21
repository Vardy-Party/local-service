using Microsoft.Extensions.Logging;
using Xunit;

namespace VardyParty.LocalService.Tests;

/// <summary>A fact that reports as skipped (not passed) off Linux.</summary>
public sealed class LinuxFactAttribute : FactAttribute
{
    public LinuxFactAttribute()
    {
        if (!OperatingSystem.IsLinux())
        {
            Skip = "Linux only";
        }
    }
}

public sealed record LogLine(LogLevel Level, string Message, Exception? Error);

/// <summary>Collects every log line, so a test can assert on level, text and exception.</summary>
public sealed class ListLoggerProvider : ILoggerProvider
{
    public List<LogLine> Lines { get; } = [];

    public ILogger CreateLogger(string categoryName) => new Logger(this);

    public void Dispose()
    {
    }

    public List<LogLine> Snapshot()
    {
        lock (Lines)
        {
            return [.. Lines];
        }
    }

    private sealed class Logger(ListLoggerProvider owner) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (owner.Lines)
            {
                owner.Lines.Add(new LogLine(logLevel, formatter(state, exception), exception));
            }
        }
    }
}