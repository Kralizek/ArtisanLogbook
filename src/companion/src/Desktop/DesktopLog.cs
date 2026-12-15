using System.Security;

using Microsoft.Extensions.Logging;

namespace ArtisanLogbook.Desktop;

internal sealed class DesktopLog(string directory) : ILoggerProvider
{
    internal const int MaximumBytes = 512 * 1024;
    private readonly object _gate = new();
    private volatile bool _unavailable;
    public bool Unavailable => _unavailable;
    public string DirectoryPath => directory;

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);
    public void Dispose() { }

    public void Record(LogLevel level, string category, EventId eventId, Exception? error)
    {
        // Do not call the formatter or persist scopes, arguments, or exception messages: these can contain
        // private paths, authentication URLs, or provider identifiers, including in framework diagnostics.
        string line = FormattableString.Invariant(
            $"{DateTimeOffset.UtcNow:O} {level} {category} [{eventId.Id}:{eventId.Name}] {error?.GetType().Name}\n");
        lock (_gate)
        {
            if (_unavailable) return;
            try
            {
                Directory.CreateDirectory(directory);
                string current = Path.Combine(directory, "desktop.log");
                if (File.Exists(current) && new FileInfo(current).Length + System.Text.Encoding.UTF8.GetByteCount(line) > MaximumBytes)
                    File.Move(current, Path.Combine(directory, "desktop.previous.log"), overwrite: true);
                File.AppendAllText(current, line);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
            {
                _unavailable = true;
            }
        }
    }

    private sealed class Logger(DesktopLog owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning ||
            category.StartsWith("ArtisanLogbook.", StringComparison.Ordinal);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel)) owner.Record(logLevel, category, eventId, exception);
        }
    }
}
