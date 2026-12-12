using System.Text.Json.Serialization;

namespace ArtisanLogbook.Runtime;

public sealed record CompanionSettings
{
    public const int CurrentVersion = 1;

    public required int Version { get; init; }
    public required IReadOnlyList<string> InstallationRoots { get; init; }
    public MonitoringSettings Monitoring { get; init; } = new();
    public HttpSettings Http { get; init; } = new();

    /// <summary>
    /// Automatic background synchronization preferences; absent in older files, which therefore keep it disabled.
    /// Written only once it has been configured, so unconfigured files stay readable by earlier Companions.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SynchronizationSettings? Synchronization { get; init; }

    public static CompanionSettings ForRoots(params string[] roots) =>
        new() { Version = CurrentVersion, InstallationRoots = roots };
}

public sealed record MonitoringSettings
{
    public bool Enabled { get; init; } = true;
    public int ReconciliationIntervalSeconds { get; init; } = 3600;
}

public sealed record HttpSettings
{
    public int PreferredPort { get; init; } = 48721;
}

/// <summary>The one automatic synchronization destination of a serving host. Never contains credentials.</summary>
public sealed record SynchronizationSettings
{
    public const int DefaultIntervalSeconds = 300;
    public const int MinimumIntervalSeconds = 60;
    public const int MaximumIntervalSeconds = 86400;
    public const int DefaultTargetBatchMebibytes = 8;
    public const int MaximumTargetBatchMebibytes = 1024;

    public bool Enabled { get; init; }
    public SynchronizationProvider? Provider { get; init; }

    /// <summary>Absolute trusted shared directory; only for <see cref="SynchronizationProvider.Directory"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Directory { get; init; }

    public int IntervalSeconds { get; init; } = DefaultIntervalSeconds;
    public int TargetBatchMebibytes { get; init; } = DefaultTargetBatchMebibytes;
}

[JsonConverter(typeof(JsonStringEnumConverter<SynchronizationProvider>))]
public enum SynchronizationProvider
{
    /// <summary>The OneDrive connection persisted by 'sync onedrive login'.</summary>
    [JsonStringEnumMemberName("onedrive")]
    OneDrive,

    /// <summary>A trusted shared local directory.</summary>
    [JsonStringEnumMemberName("directory")]
    Directory
}

public enum SettingsStatus { Loaded, Missing, Invalid, Unsupported, Unreadable }

public sealed record SettingsLoadResult(
    SettingsStatus Status, CompanionSettings? Settings, string? Diagnostic, string? Revision = null)
{
    public bool CanSave => Status is SettingsStatus.Loaded or SettingsStatus.Missing;
}

public sealed class CompanionSettingsException(string message) : IOException(message);
