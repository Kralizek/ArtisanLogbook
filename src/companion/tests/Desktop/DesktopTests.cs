using System.Net;
using System.Net.Sockets;

using ArtisanLogbook.Desktop;
using ArtisanLogbook.Runtime;

using Microsoft.Extensions.Logging;

using NUnit.Framework;

namespace Tests.Desktop;

[TestFixture]
public sealed class DesktopTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);
    private string _root = null!;
    private ApplicationPaths _paths = null!;
    private DesktopLog _log = null!;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), $"artisan-desktop-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
        _paths = new(CompanionPlatform.Windows, _root, _root, null, _root, _root);
        _log = new(Path.Combine(_root, "logs"));
    }

    [TearDown]
    public void TearDown()
    {
        _log.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    [Test]
    public async Task OpensOnlyTheBoundEndpointAndReleasesOwnershipBeforeRestart()
    {
        using TcpListener occupied = new(IPAddress.Loopback, 0) { ExclusiveAddressUse = true };
        occupied.Start();
        int preferred = ((IPEndPoint)occupied.LocalEndpoint).Port;
        var store = new CompanionSettingsStore(_paths);
        CompanionSettings settings = CompanionSettings.ForRoots();
        store.Save(settings with { Http = settings.Http with { PreferredPort = preferred } });
        using (var original = new DesktopSession(_paths, _log, verbose: false))
        {
            try
            {
                var controls = await original.WaitUntilReadyAsync().WaitAsync(Deadline);
                Uri dashboard = controls.BrowserTarget(settings: false);
                Uri companionSettings = controls.BrowserTarget(settings: true);
                Assert.Multiple(() =>
                {
                    Assert.That(dashboard.Port, Is.Not.EqualTo(preferred));
                    Assert.That(dashboard.AbsolutePath, Is.EqualTo("/"));
                    Assert.That(companionSettings, Is.EqualTo(new Uri(dashboard, "/companion")));
                    Assert.That(controls.Read().Collection, Is.EqualTo("No game installation configured"));
                    Assert.That(controls.Read().Synchronization, Is.EqualTo("Synchronization off"));
                    Assert.That(controls.Synchronize, Throws.TypeOf<SynchronizationRequestException>());
                });
                using HttpClient http = new() { Timeout = Deadline };
                Assert.That(await http.GetStringAsync(companionSettings), Does.Contain("id=\"root\""));
                using var duplicate = new DesktopSession(_paths, _log, verbose: false);
                Assert.ThrowsAsync<CompanionHostInUseException>(async () => await duplicate.Completion.WaitAsync(Deadline));
                Assert.That(duplicate.Current, Is.Null);
            }
            finally { await original.StopAsync().WaitAsync(Deadline); }
        }

        string destination = Path.Combine(_root, "synthetic-remote");
        Directory.CreateDirectory(destination);
        store.Save(settings with
        {
            Synchronization = new SynchronizationSettings
            {
                Enabled = true,
                Provider = SynchronizationProvider.Directory,
                Directory = destination
            }
        });
        using var restarted = new DesktopSession(_paths, _log, verbose: false);
        try
        {
            var controls = await restarted.WaitUntilReadyAsync().WaitAsync(Deadline);
            Assert.That(controls.Synchronize, Throws.Nothing);
            Assert.That(controls.Read().Synchronization, Is.Not.EqualTo("Synchronization off"));
        }
        finally { await restarted.StopAsync().WaitAsync(Deadline); }
        using FileStream ownership = CompanionHost.AcquireOwnership(_paths);
    }

    [Test]
    public async Task InvalidSettingsDoNotExposeAnEndpointAndCanBeRepairedBeforeRelaunch()
    {
        await File.WriteAllTextAsync(_paths.SettingsFile, "not json");
        using (var failed = new DesktopSession(_paths, _log, verbose: false))
        {
            Assert.ThrowsAsync<CompanionSettingsException>(async () => await failed.WaitUntilReadyAsync().WaitAsync(Deadline));
            Assert.That(failed.Current, Is.Null);
        }
        File.Delete(_paths.SettingsFile);
        Directory.CreateDirectory(_paths.ApplicationStateDatabase);
        using var recovered = new DesktopSession(_paths, _log, verbose: false);
        try
        {
            var controls = await recovered.WaitUntilReadyAsync().WaitAsync(Deadline);
            Assert.That(controls.Read().Runtime, Is.EqualTo("Running with limited functionality"));
        }
        finally { await recovered.StopAsync().WaitAsync(Deadline); }
    }

    [Test]
    public void StartupRegistrationQuotesPathsAndUsesActualRegistration()
    {
        const string executable = @"C:\Program Files\Artisan Logbook\ArtisanLogbook.Desktop.exe";
        string? value = "\"C:\\Previous Location\\ArtisanLogbook.Desktop.exe\"";
        int writes = 0;
        var startup = new StartupRegistration(executable, () => value, next => { value = next; writes++; });
        Assert.That(startup.Read(), Is.EqualTo(StartupState.OtherPath));
        startup.SetEnabled(true);
        startup.SetEnabled(true);
        Assert.That(value, Is.EqualTo($"\"{executable}\""));
        Assert.That(startup.Read(), Is.EqualTo(StartupState.Registered));
        startup.SetEnabled(false);
        startup.SetEnabled(false);
        Assert.That(value, Is.Null);
        Assert.That(writes, Is.EqualTo(2));
        var denied = new StartupRegistration(executable, () => value, _ => throw new UnauthorizedAccessException());
        Assert.That(() => denied.SetEnabled(true), Throws.TypeOf<UnauthorizedAccessException>());
        Assert.That(denied.Read(), Is.EqualTo(StartupState.Off));
    }

    [TestCase(SynchronizationState.AuthenticationRequired, "OneDrive sign-in required", false)]
    [TestCase(SynchronizationState.Backoff, "Synchronization will retry", true)]
    [TestCase(SynchronizationState.InterventionRequired, "Synchronization needs attention", true)]
    [TestCase(SynchronizationState.Faulted, "Synchronization stopped unexpectedly", false)]
    public void SynchronizationProblemsDoNotOverrideCollectionOrImplyFreshness(
        SynchronizationState state, string description, bool canRequest)
    {
        var status = TrayStatus.From(CompanionLifecycleState.Running, false, MonitoringPhase.Reconciling, hasRoots: true,
            new() { State = state, LastSuccessAt = DateTimeOffset.UnixEpoch });
        Assert.Multiple(() =>
        {
            Assert.That(status.Collection, Is.EqualTo("Collecting local history"));
            Assert.That(status.Synchronization, Is.EqualTo(description));
            Assert.That(status.CanSynchronize, Is.EqualTo(canRequest));
            Assert.That(status.LastSuccess, Is.EqualTo(DateTimeOffset.UnixEpoch));
        });
    }

    [Test]
    public void DiagnosticsRotateAndNeverPersistLogArgumentsOrExceptionDetails()
    {
        Directory.CreateDirectory(_log.DirectoryPath);
        string current = Path.Combine(_log.DirectoryPath, "desktop.log");
        string previous = Path.Combine(_log.DirectoryPath, "desktop.previous.log");
        File.WriteAllText(current, new string('x', DesktopLog.MaximumBytes));
        File.WriteAllText(previous, "old log");
        ILogger logger = _log.CreateLogger("ArtisanLogbook.Test");
        logger.LogError(new EventId(42, "SafeOperationalEvent"),
            new IOException("https://provider.invalid/private-upload"), "Bearer {Token}", "private-token");
        string entry = File.ReadAllText(current);
        Assert.Multiple(() =>
        {
            Assert.That(entry, Does.Contain("SafeOperationalEvent").And.Contain("IOException"));
            Assert.That(entry, Does.Not.Contain("private-"));
            Assert.That(new FileInfo(previous).Length, Is.EqualTo(DesktopLog.MaximumBytes));
        });
        using var unavailable = new DesktopLog(current);
        Assert.DoesNotThrow(() => unavailable.Record(LogLevel.Error, "Test", default, null));
        Assert.That(unavailable.Unavailable, Is.True);
    }
}
