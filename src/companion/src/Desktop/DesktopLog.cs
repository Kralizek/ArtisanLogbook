using System.Security;

using ArtisanLogbook.Runtime;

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

    public void Record(LogLevel level, string category, EventId eventId, Exception? error,
        IReadOnlyList<KeyValuePair<string, object?>>? properties = null)
    {
        string fields = properties is null ? "" : string.Concat(properties.Select(field => SafeField(eventId, field)));
        string line = FormattableString.Invariant(
            $"{DateTimeOffset.UtcNow:O} {level} {category} [{eventId.Id}:{eventId.Name}]{fields} {error?.GetType().Name}\n");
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

    // Never format the original message or serialize structured arguments generically.
    private static string SafeField(EventId eventId, KeyValuePair<string, object?> field)
    {
        (string key, object? value) = field;
        if (eventId == CompanionEvents.Listening && key == "ListeningUrl" && value is string address &&
            Uri.TryCreate(address, UriKind.Absolute, out Uri? url) && url.IsLoopback && url.Scheme == Uri.UriSchemeHttp)
            return FormattableString.Invariant($" ListeningPort={url.Port}");

        bool allowed =
            (eventId == CompanionEvents.SynchronizationPreference && key == "SynchronizationEnabled" && value is "on" or "off") ||
            (eventId == CompanionEvents.SynchronizationPreference && key == "SynchronizationIntervalSeconds" && value is int and > 0) ||
            (eventId == CompanionEvents.SynchronizationProblem && key is "RetrySeconds" or "IssueCount" && value is int and >= 0) ||
            (eventId == CompanionEvents.SynchronizationProblem && key == "SynchronizationProblem" &&
                value is "configuration-required" or "authentication-required" or "permission-denied" or "quota-exceeded"
                    or "root-unavailable" or "namespace-unavailable" or "initialization-required" or "remote-rejected" or "request-rejected"
                    or "configuration-changed" or "busy" or "network" or "throttled" or "server" or "unavailable"
                    or "integrity" or "unexpected") ||
            (eventId == CompanionEvents.SynchronizationCompleted &&
                key is "PublishedChanges" or "PublishedBatches" or "ImportedChanges" or "ImportedBatches" &&
                (value is int and >= 0 || value is long and >= 0));
        return allowed ? FormattableString.Invariant($" {key}={value}") : "";
    }

    private sealed class Logger(DesktopLog owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning ||
            category.StartsWith("ArtisanLogbook.", StringComparison.Ordinal);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
                owner.Record(logLevel, category, eventId, exception, state as IReadOnlyList<KeyValuePair<string, object?>>);
        }
    }
}
