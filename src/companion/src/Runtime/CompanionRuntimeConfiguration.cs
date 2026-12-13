using ArtisanLogbook.RemoteStorage.OneDrive;

namespace ArtisanLogbook.Runtime;

public sealed record CompanionInvocationOverrides(
    string? Database = null, bool? Monitoring = null, int? ReconciliationIntervalSeconds = null, int? Port = null,
    bool? Synchronization = null, int? SynchronizationIntervalSeconds = null);

/// <summary>Internal configuration snapshot with saved preferences and invocation-only overrides kept separate.</summary>
public sealed record CompanionRuntimeConfiguration
{
    public string DatabasePath { get; }
    public CompanionSettings? PersistedPreferences { get; }
    public CompanionInvocationOverrides InvocationOverrides { get; }

    /// <summary>Saved preferences with invocation overrides applied; <see cref="CompanionSettings.Synchronization"/> stays the saved value.</summary>
    public CompanionSettings EffectiveSettings { get; }

    /// <summary>Whether a OneDrive connection existed at startup; it supplies the synchronization default.</summary>
    public bool OneDriveConnected { get; }

    /// <summary>What automatic synchronization does in this host (startup-only).</summary>
    public EffectiveSynchronizationSettings Synchronization { get; }

    private CompanionRuntimeConfiguration(
        string databasePath, CompanionSettings? persistedPreferences, CompanionInvocationOverrides overrides, bool oneDriveConnected)
    {
        DatabasePath = databasePath;
        PersistedPreferences = persistedPreferences is null ? null : CompanionSettingsStore.Validate(persistedPreferences);
        InvocationOverrides = overrides;
        OneDriveConnected = oneDriveConnected;
        CompanionSettings preferences = PersistedPreferences ?? CompanionSettings.ForRoots();
        EffectiveSettings = CompanionSettingsStore.Validate(preferences with
        {
            Monitoring = preferences.Monitoring with
            {
                Enabled = overrides.Monitoring ?? preferences.Monitoring.Enabled,
                ReconciliationIntervalSeconds = overrides.ReconciliationIntervalSeconds ??
                    preferences.Monitoring.ReconciliationIntervalSeconds
            },
            Http = preferences.Http with { PreferredPort = overrides.Port ?? preferences.Http.PreferredPort }
        });
        Synchronization = EffectiveSynchronizationSettings.Resolve(PersistedPreferences?.Synchronization, oneDriveConnected,
            overrides.Synchronization, overrides.SynchronizationIntervalSeconds);
    }

    /// <summary>Pure resolution of a new saved snapshot; explicit invocation overrides remain authoritative.</summary>
    public CompanionRuntimeConfiguration WithPersistedPreferences(CompanionSettings? preferences) =>
        new(DatabasePath, preferences, InvocationOverrides, OneDriveConnected);

    /// <summary>
    /// Whether this installation has a OneDrive connection. An unreadable connection counts as absent here; synchronizing
    /// or 'sync onedrive status' reports it.
    /// </summary>
    public static bool HasOneDriveConnection(ApplicationPaths paths)
    {
        try
        {
            return new OneDriveConnectionStore(paths.OneDriveDirectory).Load() is not null;
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static CompanionRuntimeConfiguration Resolve(
        ApplicationPaths paths, CompanionSettingsStore store, string? database = null,
        bool? monitoring = null, int? reconciliationIntervalSeconds = null, int? port = null,
        bool? synchronization = null, int? synchronizationIntervalSeconds = null)
    {
        SettingsLoadResult loaded = store.Load();
        if (!loaded.CanSave)
            throw new CompanionSettingsException(loaded.Diagnostic!);
        return new(paths.ResolveDatabase(database), loaded.Settings,
            new(database, monitoring, reconciliationIntervalSeconds, port, synchronization, synchronizationIntervalSeconds),
            HasOneDriveConnection(paths));
    }
}

/// <summary>Where the effective automatic synchronization choice came from, highest precedence first.</summary>
public enum SynchronizationPreferenceSource
{
    /// <summary>A 'serve --sync' option for this run only; never saved.</summary>
    Invocation,

    /// <summary>An explicit saved choice ('sync ... enable' or 'sync disable').</summary>
    Saved,

    /// <summary>No explicit choice was saved and OneDrive is connected, which implies OneDrive synchronization.</summary>
    OneDriveConnection,

    /// <summary>No explicit choice and no connection: off.</summary>
    Default
}

/// <summary>
/// The automatic synchronization behavior of one host, resolved as: invocation override &gt; explicit saved preference
/// &gt; OneDrive connection &gt; disabled. Resolution is pure and never writes settings.
/// </summary>
public sealed record EffectiveSynchronizationSettings
{
    public bool Enabled { get; init; }
    public SynchronizationProvider? Provider { get; init; }
    public string? Directory { get; init; }
    public int IntervalSeconds { get; init; } = SynchronizationSettings.DefaultIntervalSeconds;
    public int TargetBatchMebibytes { get; init; } = SynchronizationSettings.DefaultTargetBatchMebibytes;
    public SynchronizationPreferenceSource Source { get; init; } = SynchronizationPreferenceSource.Default;

    public static EffectiveSynchronizationSettings Resolve(SynchronizationSettings? saved, bool oneDriveConnected,
        bool? enabled = null, int? intervalSeconds = null)
    {
        // A connection only supplies a destination when none was chosen, and only enables when no choice was saved.
        SynchronizationProvider? provider = saved?.Provider ?? (oneDriveConnected ? SynchronizationProvider.OneDrive : null);
        bool implied = oneDriveConnected && provider == SynchronizationProvider.OneDrive;
        SynchronizationPreferenceSource source = enabled is not null ? SynchronizationPreferenceSource.Invocation
            : saved?.Enabled is not null ? SynchronizationPreferenceSource.Saved
            : implied ? SynchronizationPreferenceSource.OneDriveConnection
            : SynchronizationPreferenceSource.Default;
        return new()
        {
            Enabled = enabled ?? saved?.Enabled ?? implied,
            Provider = provider,
            Directory = provider == SynchronizationProvider.Directory ? saved?.Directory : null,
            IntervalSeconds = intervalSeconds ?? saved?.IntervalSeconds ?? SynchronizationSettings.DefaultIntervalSeconds,
            TargetBatchMebibytes = saved?.TargetBatchMebibytes ?? SynchronizationSettings.DefaultTargetBatchMebibytes,
            Source = source
        };
    }
}
