using Microsoft.Extensions.Logging;

namespace Drive.Sync.Tests.Fakes;

/// <summary>Writes the daemon's log to the file named by DRIVE_TEST_LOG, for diagnosing a failing test. Off by default.</summary>
internal sealed class FileLoggerFactory : ILoggerFactory
{
    private static readonly object Gate = new();
    private readonly string _path;

    private FileLoggerFactory(string path) => _path = path;

    public static ILoggerFactory? FromEnvironment() =>
        Environment.GetEnvironmentVariable("DRIVE_TEST_LOG") is { Length: > 0 } path ? new FileLoggerFactory(path) : null;

    public void AddProvider(ILoggerProvider provider)
    {
    }

    public ILogger CreateLogger(string categoryName) => new FileLogger(_path, categoryName);

    public void Dispose()
    {
    }

    private sealed class FileLogger(string path, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Gate)
            {
                File.AppendAllText(path, $"{DateTime.UtcNow:HH:mm:ss.fff} {logLevel} {category}: {formatter(state, exception)} {exception}\n");
            }
        }
    }
}
