using System.Text.Json;

using ArtisanLogbook.Runtime;

using NUnit.Framework;

namespace Tests.Cli;

[TestFixture]
public sealed class CompanionSettingsTests
{
    private string _directory = null!;
    private ApplicationPaths _paths = null!;
    private CompanionSettingsStore _store = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), "ArtisanLogbook.Settings.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        _paths = new(CompanionPlatform.Linux, _directory, _directory, null, _directory);
        _store = new(_paths);
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_directory, recursive: true);

    [Test]
    public void MissingSettingsDoNotCreateAnything()
    {
        Assert.That(_store.Load().Status, Is.EqualTo(SettingsStatus.Missing));
        Assert.That(Directory.Exists(_paths.DataDirectory), Is.False);
        Assert.That(_paths.SettingsFile, Is.EqualTo(Path.Combine(Path.GetDirectoryName(_paths.ResolveDatabase(null))!, "settings.json")));
    }

    [Test]
    public void HumanReadableVersionedRoundTripNormalizesMultipleRootsWithoutDatabase()
    {
        string first = Path.Combine(_directory, "wow");
        string second = Path.Combine(_directory, "other");
        _store.Save(CompanionSettings.ForRoots(first + Path.DirectorySeparatorChar, second));
        SettingsLoadResult loaded = _store.Load();
        Assert.That(loaded.Status, Is.EqualTo(SettingsStatus.Loaded), loaded.Diagnostic);
        Assert.That(loaded.Settings!.Version, Is.EqualTo(1));
        Assert.That(loaded.Settings.InstallationRoots, Is.EqualTo(new[] { first, second }));
        string json = File.ReadAllText(_store.FilePath);
        Assert.That(json, Does.Contain("\n").And.Contain("\"version\": 1").And.Contain("\"installationRoots\""));
        Assert.That(Directory.GetFiles(_paths.DataDirectory), Is.EqualTo(new[] { _store.FilePath }));
        Assert.That(File.Exists(_paths.ResolveDatabase(null)), Is.False);
    }

    [TestCase("{", SettingsStatus.Invalid)]
    [TestCase("null", SettingsStatus.Invalid)]
    [TestCase("[]", SettingsStatus.Invalid)]
    [TestCase("{}", SettingsStatus.Invalid)]
    [TestCase("""{"version":"1","installationRoots":[]}""", SettingsStatus.Invalid)]
    [TestCase("""{"version":0,"installationRoots":[]}""", SettingsStatus.Invalid)]
    [TestCase("""{"version":1.5,"installationRoots":[]}""", SettingsStatus.Invalid)]
    [TestCase("""{"version":2,"future":true}""", SettingsStatus.Unsupported)]
    [TestCase("""{"version":1}""", SettingsStatus.Invalid)]
    [TestCase("""{"version":1,"installationRoots":null}""", SettingsStatus.Invalid)]
    [TestCase("""{"version":1,"installationRoots":[null]}""", SettingsStatus.Invalid)]
    [TestCase("""{"version":1,"installationRoots":["relative"]}""", SettingsStatus.Invalid)]
    [TestCase("""{"version":1,"installationRoots":[],"other":true}""", SettingsStatus.Invalid)]
    [TestCase("""{"version":1,"version":1,"installationRoots":[]}""", SettingsStatus.Invalid)]
    [TestCase("""{"version":1,"installationRoots":[],"monitoring":null}""", SettingsStatus.Invalid)]
    [TestCase("""{"version":1,"installationRoots":[],"http":null}""", SettingsStatus.Invalid)]
    [TestCase("""{"version":1,"installationRoots":[],"monitoring":{"enabled":"true"}}""", SettingsStatus.Invalid)]
    [TestCase("""{"version":1,"installationRoots":[],"monitoring":{"other":true}}""", SettingsStatus.Invalid)]
    [TestCase("""{"version":1,"installationRoots":[],"monitoring":{"enabled":true,"enabled":false}}""", SettingsStatus.Invalid)]
    [TestCase("""{"version":1,"installationRoots":[],"monitoring":{"reconciliationIntervalSeconds":0}}""", SettingsStatus.Invalid)]
    [TestCase("""{"version":1,"installationRoots":[],"monitoring":{"reconciliationIntervalSeconds":86401}}""", SettingsStatus.Invalid)]
    [TestCase("""{"version":1,"installationRoots":[],"http":{"preferredPort":0}}""", SettingsStatus.Invalid)]
    [TestCase("""{"version":1,"installationRoots":[],"http":{"preferredPort":65536}}""", SettingsStatus.Invalid)]
    [TestCase("""{"version":1,"installationRoots":[],"http":{"other":1}}""", SettingsStatus.Invalid)]
    public void InvalidOrUnsupportedSettingsAreNeverOverwritten(string json, SettingsStatus status)
    {
        Directory.CreateDirectory(_paths.DataDirectory);
        File.WriteAllText(_store.FilePath, json);
        byte[] before = File.ReadAllBytes(_store.FilePath);
        SettingsLoadResult loaded = _store.Load();
        Assert.That(loaded.Status, Is.EqualTo(status), loaded.Diagnostic);
        Assert.That(loaded.Diagnostic, Does.Contain(_store.FilePath));
        Assert.That(() => _store.Save(CompanionSettings.ForRoots(_directory)), Throws.TypeOf<CompanionSettingsException>());
        Assert.That(File.ReadAllBytes(_store.FilePath), Is.EqualTo(before));
        Assert.That(File.Exists(_paths.ResolveDatabase(null)), Is.False);
    }

    [Test]
    public void LegacyVersionOneLoadsDefaultsWithoutModification()
    {
        Directory.CreateDirectory(_paths.DataDirectory);
        const string json = """{"version":1,"installationRoots":[]}""";
        File.WriteAllText(_store.FilePath, json);
        CompanionSettings settings = _store.Load().Settings!;
        Assert.Multiple(() =>
        {
            Assert.That(CompanionSettings.CurrentVersion, Is.EqualTo(1));
            Assert.That(settings.Monitoring.Enabled, Is.True);
            Assert.That(settings.Monitoring.ReconciliationIntervalSeconds, Is.EqualTo(3600));
            Assert.That(settings.Http.PreferredPort, Is.EqualTo(48721));
            Assert.That(File.ReadAllText(_store.FilePath), Is.EqualTo(json));
        });
    }

    [TestCase(null, true)]
    [TestCase("""{"version":1,"installationRoots":[]}""", true)]
    [TestCase("""{"version":1,"installationRoots":[],"monitoring":{}}""", true)]
    [TestCase("""{"version":1,"installationRoots":[],"monitoring":{"reconciliationIntervalSeconds":120}}""", true)]
    [TestCase("""{"version":1,"installationRoots":[],"monitoring":{"enabled":true}}""", true)]
    [TestCase("""{"version":1,"installationRoots":[],"monitoring":{"enabled":false}}""", false)]
    public void DefaultsAndLegacyPreferencesResolveWithoutWrites(string? json, bool enabled)
    {
        if (json is not null)
        {
            Directory.CreateDirectory(_paths.DataDirectory);
            File.WriteAllText(_store.FilePath, json);
        }
        CompanionRuntimeConfiguration configuration = CompanionRuntimeConfiguration.Resolve(_paths, _store);
        Assert.That(configuration.EffectiveSettings.Monitoring.Enabled, Is.EqualTo(enabled));
        Assert.That(configuration.PersistedPreferences?.Monitoring.Enabled, Is.EqualTo(json is null ? null : (bool?)enabled));
        Assert.That(File.Exists(_store.FilePath), Is.EqualTo(json is not null));
        if (json is not null) Assert.That(File.ReadAllText(_store.FilePath), Is.EqualTo(json));
        Assert.That(CompanionRuntimeConfiguration.Resolve(_paths, _store, monitoring: false)
            .EffectiveSettings.Monitoring.Enabled, Is.False);
        Assert.That(CompanionRuntimeConfiguration.Resolve(_paths, _store, monitoring: true)
            .EffectiveSettings.Monitoring.Enabled, Is.True);
    }

    [Test]
    public void ExplicitFalseSurvivesSavingAndUnrelatedPreferenceUpdates()
    {
        _store.Save(CompanionSettings.ForRoots(_directory) with { Monitoring = new() { Enabled = false } });
        Assert.That(File.ReadAllText(_store.FilePath), Does.Contain("\"enabled\": false"));
        CompanionSettings saved = _store.Load().Settings!;
        _store.Save(saved with { Http = new() { PreferredPort = 12345 } });
        CompanionRuntimeConfiguration configuration = CompanionRuntimeConfiguration.Resolve(_paths, _store);
        Assert.That(configuration.PersistedPreferences!.Monitoring.Enabled, Is.False);
        Assert.That(configuration.EffectiveSettings.Monitoring.Enabled, Is.False);
    }

    [Test]
    public void PreferencesRoundTripAndInvocationOverridesNeverPersist()
    {
        CompanionSettings settings = CompanionSettings.ForRoots(_directory) with
        {
            Monitoring = new() { Enabled = true, ReconciliationIntervalSeconds = 120 },
            Http = new() { PreferredPort = 12345 }
        };
        _store.Save(settings);
        SettingsLoadResult loaded = _store.Load();
        Assert.That(loaded.Settings!.Monitoring, Is.EqualTo(settings.Monitoring));
        Assert.That(loaded.Settings.Http, Is.EqualTo(settings.Http));
        byte[] before = File.ReadAllBytes(_store.FilePath);
        CompanionRuntimeConfiguration persisted = CompanionRuntimeConfiguration.Resolve(_paths, _store);
        Assert.That(persisted.EffectiveSettings.Monitoring, Is.EqualTo(settings.Monitoring));
        Assert.That(persisted.EffectiveSettings.Http, Is.EqualTo(settings.Http));
        Assert.That(persisted.PersistedPreferences!.Monitoring, Is.EqualTo(settings.Monitoring));
        Assert.That(persisted.PersistedPreferences.Http, Is.EqualTo(settings.Http));
        Assert.That(persisted.PersistedPreferences.InstallationRoots, Is.EqualTo(settings.InstallationRoots));
        Assert.That(persisted.InvocationOverrides, Is.EqualTo(new CompanionInvocationOverrides()));
        CompanionRuntimeConfiguration effective = CompanionRuntimeConfiguration.Resolve(
            _paths, _store, "override.duckdb", false, 30, 23456);
        Assert.Multiple(() =>
        {
            Assert.That(effective.DatabasePath, Is.EqualTo(Path.Combine(_directory, "override.duckdb")));
            Assert.That(effective.EffectiveSettings.Monitoring.Enabled, Is.False);
            Assert.That(effective.EffectiveSettings.Monitoring.ReconciliationIntervalSeconds, Is.EqualTo(30));
            Assert.That(effective.EffectiveSettings.Http.PreferredPort, Is.EqualTo(23456));
            Assert.That(effective.PersistedPreferences!.Monitoring, Is.EqualTo(settings.Monitoring));
            Assert.That(effective.PersistedPreferences.Http, Is.EqualTo(settings.Http));
            Assert.That(effective.InvocationOverrides, Is.EqualTo(new CompanionInvocationOverrides("override.duckdb", false, 30, 23456)));
            Assert.That(File.ReadAllBytes(_store.FilePath), Is.EqualTo(before));
            Assert.That(_store.Load().Revision, Is.EqualTo(loaded.Revision));
        });
    }

    [TestCase(0, 48721)]
    [TestCase(86401, 48721)]
    [TestCase(60, 0)]
    [TestCase(60, 65536)]
    public void InvalidRuntimePreferencesCannotBeSaved(int interval, int port)
    {
        CompanionSettings settings = CompanionSettings.ForRoots() with
        {
            Monitoring = new() { ReconciliationIntervalSeconds = interval },
            Http = new() { PreferredPort = port }
        };
        Assert.That(() => _store.Save(settings), Throws.ArgumentException);
        Assert.That(File.Exists(_store.FilePath), Is.False);
    }

    [TestCase(null, true, true)]
    [TestCase(false, false, false)]
    [TestCase(true, true, true)]
    public void NewSavedSnapshotCannotDiscardInvocationOverride(bool? invocation, bool firstEffective, bool updatedEffective)
    {
        CompanionRuntimeConfiguration initial = CompanionRuntimeConfiguration.Resolve(_paths, _store, monitoring: invocation);
        Assert.That(initial.PersistedPreferences, Is.Null);
        Assert.That(initial.EffectiveSettings.Monitoring.Enabled, Is.EqualTo(firstEffective));
        CompanionSettings saved = CompanionSettings.ForRoots() with { Monitoring = new() { Enabled = true } };
        CompanionRuntimeConfiguration updated = initial.WithPersistedPreferences(saved);
        Assert.Multiple(() =>
        {
            Assert.That(updated.PersistedPreferences!.Monitoring.Enabled, Is.True);
            Assert.That(updated.EffectiveSettings.Monitoring.Enabled, Is.EqualTo(updatedEffective));
            Assert.That(updated.InvocationOverrides.Monitoring, Is.EqualTo(invocation));
            Assert.That(updated.InvocationOverrides, Is.SameAs(initial.InvocationOverrides));
            Assert.That(File.Exists(_store.FilePath), Is.False, "Pure resolution is not runtime mutation or persistence.");
            Assert.That(CompanionSettings.CurrentVersion, Is.EqualTo(1));
        });
        CompanionRuntimeConfiguration disabled = updated.WithPersistedPreferences(
            saved with { Monitoring = new() { Enabled = false } });
        Assert.That(disabled.EffectiveSettings.Monitoring.Enabled, Is.EqualTo(invocation ?? false));
    }

    [Test]
    public void DirectoryAtSettingsPathIsUnreadableAndCannotBeReplaced()
    {
        Directory.CreateDirectory(_store.FilePath);
        Assert.That(_store.Load().Status, Is.EqualTo(SettingsStatus.Unreadable));
        Assert.That(() => _store.Save(CompanionSettings.ForRoots()), Throws.TypeOf<CompanionSettingsException>());
        Assert.That(Directory.Exists(_store.FilePath), Is.True);
    }

    [Test]
    public void DuplicateNormalizedRootsAndInvalidSaveVersionAreRejected()
    {
        Assert.That(() => _store.Save(CompanionSettings.ForRoots(_directory, _directory + Path.DirectorySeparatorChar)),
            Throws.ArgumentException);
        Assert.That(() => _store.Save(new() { Version = 2, InstallationRoots = [] }), Throws.ArgumentException);
        Assert.That(File.Exists(_store.FilePath), Is.False);
    }

    [Test]
    public void CancellationAndStaleWizardLeavePreviousConfigurationByteForByte()
    {
        _store.Save(CompanionSettings.ForRoots(_directory));
        SettingsLoadResult earlier = _store.Load();
        _store.Save(CompanionSettings.ForRoots(Path.Combine(_directory, "new")));
        byte[] before = File.ReadAllBytes(_store.FilePath);
        Assert.That(() => _store.Save(CompanionSettings.ForRoots(), new CancellationToken(canceled: true)),
            Throws.TypeOf<OperationCanceledException>());
        Assert.That(() => _store.Save(CompanionSettings.ForRoots(), expected: earlier),
            Throws.TypeOf<CompanionSettingsException>().With.Message.Contains("changed"));
        Assert.That(File.ReadAllBytes(_store.FilePath), Is.EqualTo(before));
        Assert.That(Directory.GetFiles(_paths.DataDirectory), Is.EqualTo(new[] { _store.FilePath }));
    }

    [Test]
    public async Task ReplacementReadersOnlySeeCompleteSettings()
    {
        _store.Save(CompanionSettings.ForRoots(_directory));
        Task reader = Task.Run(() =>
        {
            for (int i = 0; i < 200; i++)
            {
                using FileStream stream = new(_store.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using JsonDocument document = JsonDocument.Parse(stream);
                Assert.That(document.RootElement.GetProperty("version").GetInt32(), Is.EqualTo(1));
                Assert.That(document.RootElement.GetProperty("installationRoots").GetArrayLength(), Is.EqualTo(1));
            }
        });
        try
        {
            for (int i = 0; i < 30; i++)
            {
                byte[] before = File.ReadAllBytes(_store.FilePath);
                try
                {
                    _store.Save(CompanionSettings.ForRoots(
                        Path.Combine(_directory, i.ToString(System.Globalization.CultureInfo.InvariantCulture))));
                }
                catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows())
                {
                    // Windows can deny replacement with concurrent handles; failure must preserve the previous file.
                    Assert.That(File.ReadAllBytes(_store.FilePath), Is.EqualTo(before));
                    Assert.That(Directory.GetFiles(_paths.DataDirectory), Is.EqualTo(new[] { _store.FilePath }));
                }
            }
        }
        finally { await reader; }
        string finalRoot = Path.Combine(_directory, "after-readers");
        _store.Save(CompanionSettings.ForRoots(finalRoot));
        Assert.That(_store.Load().Settings!.InstallationRoots, Is.EqualTo(new[] { finalRoot }));
        Assert.That(Directory.GetFiles(_paths.DataDirectory), Is.EqualTo(new[] { _store.FilePath }));
    }

    [Test]
    public void OversizedSettingsAreUnreadableAndNotOverwritten()
    {
        Directory.CreateDirectory(_paths.DataDirectory);
        using (FileStream stream = new(_store.FilePath, FileMode.CreateNew, FileAccess.Write))
            stream.SetLength(1024 * 1024 + 1);
        Assert.That(_store.Load().Status, Is.EqualTo(SettingsStatus.Unreadable));
        Assert.That(() => _store.Save(CompanionSettings.ForRoots()), Throws.TypeOf<CompanionSettingsException>());
        Assert.That(new FileInfo(_store.FilePath).Length, Is.EqualTo(1024 * 1024 + 1));
    }

    [Test]
    public void LinkedSettingsAreNotReadOrReplaced()
    {
        Directory.CreateDirectory(_paths.DataDirectory);
        string target = Path.Combine(_directory, "external.json");
        File.WriteAllText(target, """{"version":1,"installationRoots":[]}""");
        byte[] before = File.ReadAllBytes(target);
        File.CreateSymbolicLink(_store.FilePath, target);
        try
        {
            Assert.That(_store.Load().Status, Is.EqualTo(SettingsStatus.Unreadable));
            Assert.That(() => _store.Save(CompanionSettings.ForRoots()), Throws.TypeOf<CompanionSettingsException>());
            Assert.That(File.ReadAllBytes(target), Is.EqualTo(before));
            Assert.That(new FileInfo(_store.FilePath).LinkTarget, Is.Not.Null);
        }
        finally { File.Delete(_store.FilePath); }
    }

    [Test]
    public void WindowsRenameFailureLeavesCompleteOriginalAndCleansTemporaryFile()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Ignore("Windows sharing denies replacement; Unix write failure is covered separately.");
            return;
        }
        _store.Save(CompanionSettings.ForRoots(_directory));
        byte[] before = File.ReadAllBytes(_store.FilePath);
        using (FileStream locked = new(_store.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.That(Assert.Catch(() => _store.Save(CompanionSettings.ForRoots())),
                Is.TypeOf<IOException>().Or.TypeOf<UnauthorizedAccessException>());
        Assert.That(File.ReadAllBytes(_store.FilePath), Is.EqualTo(before));
        Assert.That(Directory.GetFiles(_paths.DataDirectory), Is.EqualTo(new[] { _store.FilePath }));
    }

    [Test]
    public void UnixPermissionsProduceExplicitReadAndSaveFailuresWithoutReplacement()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("Unix permission test; Windows path failure is covered separately.");
            return;
        }
        _store.Save(CompanionSettings.ForRoots(_directory));
        byte[] before = File.ReadAllBytes(_store.FilePath);
        UnixFileMode fileMode = File.GetUnixFileMode(_store.FilePath);
        UnixFileMode directoryMode = File.GetUnixFileMode(_paths.DataDirectory);
        try
        {
            File.SetUnixFileMode(_store.FilePath, UnixFileMode.None);
            Assert.That(_store.Load().Status, Is.EqualTo(SettingsStatus.Unreadable));
            Assert.That(() => _store.Save(CompanionSettings.ForRoots()), Throws.TypeOf<CompanionSettingsException>());
            File.SetUnixFileMode(_store.FilePath, fileMode);
            File.SetUnixFileMode(_paths.DataDirectory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            Assert.That(() => _store.Save(CompanionSettings.ForRoots()), Throws.TypeOf<UnauthorizedAccessException>());
        }
        finally
        {
            File.SetUnixFileMode(_paths.DataDirectory, directoryMode);
            File.SetUnixFileMode(_store.FilePath, fileMode);
        }
        Assert.That(File.ReadAllBytes(_store.FilePath), Is.EqualTo(before));
    }

    [Test]
    public void OlderSettingsLoadWithAutomaticSynchronizationDisabledAndAreNotRewritten()
    {
        Directory.CreateDirectory(_paths.DataDirectory);
        File.WriteAllText(_store.FilePath, """{"version":1,"installationRoots":[]}""");
        byte[] before = File.ReadAllBytes(_store.FilePath);
        CompanionRuntimeConfiguration configuration = CompanionRuntimeConfiguration.Resolve(_paths, _store);
        Assert.That(configuration.EffectiveSettings.Synchronization?.Enabled ?? false, Is.False);
        Assert.That(File.ReadAllBytes(_store.FilePath), Is.EqualTo(before), "Loading never migrates or rewrites settings.");
        _store.Save(_store.Load().Settings! with { Http = new() { PreferredPort = 50000 } }, expected: _store.Load());
        Assert.That(File.ReadAllText(_store.FilePath), Does.Not.Contain("synchronization"),
            "An unconfigured section is omitted so older Companions keep reading the file.");
    }

    [Test]
    public void SynchronizationPreferencesRoundTripAndInvalidOnesAreRejected()
    {
        string shared = Path.Combine(_directory, "shared");
        _store.Save(CompanionSettings.ForRoots() with
        {
            Synchronization = new()
            {
                Enabled = true,
                Provider = SynchronizationProvider.Directory,
                Directory = shared + Path.DirectorySeparatorChar,
                IntervalSeconds = 600,
                TargetBatchMebibytes = 4
            }
        });
        string json = File.ReadAllText(_store.FilePath);
        Assert.That(json, Does.Contain("\"provider\": \"directory\"").And.Contain("\"intervalSeconds\": 600"));
        Assert.That(json, Does.Not.Contain("token").IgnoreCase.And.Not.Contain("account").IgnoreCase);
        SynchronizationSettings loaded = _store.Load().Settings!.Synchronization!;
        Assert.That(loaded, Is.EqualTo(new SynchronizationSettings
        {
            Enabled = true,
            Provider = SynchronizationProvider.Directory,
            Directory = shared,
            IntervalSeconds = 600,
            TargetBatchMebibytes = 4
        }));

        // A trusted directory saved with the CLI is remembered while another destination is selected.
        _store.Save(CompanionSettings.ForRoots() with
        {
            Synchronization = new() { Provider = SynchronizationProvider.OneDrive, Directory = shared + Path.DirectorySeparatorChar }
        });
        Assert.That(_store.Load().Settings!.Synchronization!.Directory, Is.EqualTo(shared));

        string[] invalid =
        [
            """{"version":1,"installationRoots":[],"synchronization":{"enabled":true}}""",
            """{"version":1,"installationRoots":[],"synchronization":{"provider":"onedrive","intervalSeconds":59}}""",
            """{"version":1,"installationRoots":[],"synchronization":{"provider":"onedrive","targetBatchMebibytes":0}}""",
            """{"version":1,"installationRoots":[],"synchronization":{"provider":"directory"}}""",
            """{"version":1,"installationRoots":[],"synchronization":{"provider":"directory","directory":"relative"}}""",
            """{"version":1,"installationRoots":[],"synchronization":{"provider":"onedrive","directory":"relative"}}""",
            """{"version":1,"installationRoots":[],"synchronization":{"provider":"ftp"}}""",
            """{"version":1,"installationRoots":[],"synchronization":{"provider":"onedrive","accessToken":"x"}}"""
        ];
        foreach (string content in invalid)
        {
            File.WriteAllText(_store.FilePath, content);
            SettingsLoadResult result = _store.Load();
            Assert.That(result.Status, Is.EqualTo(SettingsStatus.Invalid), content);
            Assert.That(result.Diagnostic, Is.Not.Empty, content);
        }
        File.WriteAllText(_store.FilePath, invalid[0]);
        Assert.That(_store.Load().Diagnostic, Does.Contain("sync onedrive enable"));
    }

    [Test]
    public void InvocationOverridesTakePrecedenceOverSynchronizationPreferences()
    {
        _store.Save(CompanionSettings.ForRoots() with
        {
            Synchronization = new() { Enabled = true, Provider = SynchronizationProvider.OneDrive, IntervalSeconds = 900 }
        });
        EffectiveSynchronizationSettings saved = CompanionRuntimeConfiguration.Resolve(_paths, _store).Synchronization;
        Assert.That((saved.Enabled, saved.IntervalSeconds, saved.Source),
            Is.EqualTo((true, 900, SynchronizationPreferenceSource.Saved)));
        CompanionRuntimeConfiguration overridden = CompanionRuntimeConfiguration.Resolve(_paths, _store,
            synchronization: false, synchronizationIntervalSeconds: 120);
        Assert.That((overridden.Synchronization.Enabled, overridden.Synchronization.IntervalSeconds, overridden.Synchronization.Source),
            Is.EqualTo((false, 120, SynchronizationPreferenceSource.Invocation)));
        Assert.That(overridden.EffectiveSettings.Synchronization!.Enabled, Is.True, "Saved preferences stay as saved.");
        Assert.That(_store.Load().Settings!.Synchronization!.IntervalSeconds, Is.EqualTo(900), "Overrides are never persisted.");

        _store.Save(CompanionSettings.ForRoots());
        EffectiveSynchronizationSettings none = CompanionRuntimeConfiguration.Resolve(_paths, _store).Synchronization;
        Assert.That((none.Enabled, none.Provider, none.Source),
            Is.EqualTo((false, (SynchronizationProvider?)null, SynchronizationPreferenceSource.Default)));
        EffectiveSynchronizationSettings forced = CompanionRuntimeConfiguration.Resolve(_paths, _store, synchronization: true).Synchronization;
        Assert.That((forced.Enabled, forced.Provider), Is.EqualTo((true, (SynchronizationProvider?)null)),
            "Enabled without a destination resolves to a configuration-required state, never an arbitrary connection.");
    }

    [Test]
    public void AConnectionSuppliesTheDefaultButNeverOverridesExplicitChoices()
    {
        static EffectiveSynchronizationSettings Resolve(SynchronizationSettings? saved, bool connected, bool? invocation = null) =>
            EffectiveSynchronizationSettings.Resolve(saved, connected, invocation);

        Assert.That(Resolve(null, connected: false),
            Is.EqualTo(new EffectiveSynchronizationSettings()), "No destination: off and no remote requests.");
        Assert.That(Resolve(null, connected: true), Is.EqualTo(new EffectiveSynchronizationSettings
        {
            Enabled = true,
            Provider = SynchronizationProvider.OneDrive,
            Source = SynchronizationPreferenceSource.OneDriveConnection
        }), "An upgraded installation with a connection and no saved choice synchronizes.");
        Assert.That(Resolve(new() { IntervalSeconds = 600, TargetBatchMebibytes = 16 }, connected: true),
            Is.EqualTo(new EffectiveSynchronizationSettings
            {
                Enabled = true,
                Provider = SynchronizationProvider.OneDrive,
                IntervalSeconds = 600,
                TargetBatchMebibytes = 16,
                Source = SynchronizationPreferenceSource.OneDriveConnection
            }), "Interval and batch preferences apply to the connection default.");
        Assert.That(Resolve(new() { Enabled = false, Provider = SynchronizationProvider.OneDrive }, connected: true),
            Has.Property(nameof(EffectiveSynchronizationSettings.Enabled)).False
                .And.Property(nameof(EffectiveSynchronizationSettings.Source)).EqualTo(SynchronizationPreferenceSource.Saved),
            "An explicit disable survives a connection.");
        Assert.That(Resolve(new() { Enabled = false }, connected: true).Enabled, Is.False);
        Assert.That(Resolve(new() { Enabled = false }, connected: true, invocation: true).Enabled, Is.True);

        string shared = Path.Combine(_directory, "shared");
        EffectiveSynchronizationSettings directory = Resolve(
            new() { Enabled = true, Provider = SynchronizationProvider.Directory, Directory = shared }, connected: true);
        Assert.That((directory.Enabled, directory.Provider, directory.Directory),
            Is.EqualTo((true, (SynchronizationProvider?)SynchronizationProvider.Directory, shared)),
            "A connection never replaces a chosen directory.");
        Assert.That(Resolve(new() { Provider = SynchronizationProvider.Directory, Directory = shared }, connected: true).Enabled,
            Is.False, "A connection does not enable an unrelated destination.");
        Assert.That(Resolve(new() { Provider = SynchronizationProvider.OneDrive }, connected: false).Enabled, Is.False,
            "Without a connection a OneDrive choice alone does not enable.");
    }
}
