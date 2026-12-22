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

    private readonly List<(Func<LogLine, bool> Match, TaskCompletionSource Done)> _waiters = [];

    /// <summary>Completes when a line matching <paramref name="match"/> has been logged (already or later); no polling.</summary>
    public Task WaitForLineAsync(Func<LogLine, bool> match)
    {
        lock (Lines)
        {
            if (Lines.Any(match))
            {
                return Task.CompletedTask;
            }

            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add((match, done));
            return done.Task;
        }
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
                // Under the same lock that WaitForLineAsync registers under, so a waiter is either completed here or sees the line already.
                var line = new LogLine(logLevel, formatter(state, exception), exception);
                owner.Lines.Add(line);
                foreach (var waiter in owner._waiters.Where(w => w.Match(line)).ToList())
                {
                    owner._waiters.Remove(waiter);
                    waiter.Done.TrySetResult(); // continuations run asynchronously, never inside the lock
                }
            }
        }
    }
}