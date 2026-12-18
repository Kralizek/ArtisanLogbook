using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Security;

using ArtisanLogbook.Runtime;

using Microsoft.Extensions.Logging;

namespace ArtisanLogbook.Desktop;

internal sealed partial class TrayApplication : ApplicationContext
{
    private const string Title = "Artisan Logbook Companion";
    private readonly ApplicationPaths _paths;
    private readonly bool _verbose;
    private readonly DesktopLog _log;
    private readonly StartupRegistration? _startup;
    private readonly Control _dispatch = new();
    private readonly SessionWindow _sessionWindow;
    private readonly System.Windows.Forms.Timer _refresh = new() { Interval = 2000 };
    private readonly ContextMenuStrip _menu = new();
    private readonly Icon _icon = CreateJournalIcon();
    private readonly NotifyIcon _tray;
    private readonly ToolStripMenuItem _runtime = new("Starting") { Enabled = false };
    private readonly ToolStripMenuItem _collection = new() { Enabled = false };
    private readonly ToolStripMenuItem _syncStatus = new() { Enabled = false };
    private readonly ToolStripMenuItem _lastSuccess = new() { Enabled = false };
    private readonly ToolStripMenuItem _dashboard = new("Open dashboard");
    private readonly ToolStripMenuItem _settings = new("Settings");
    private readonly ToolStripMenuItem _sync = new("Synchronize now");
    private readonly ToolStripMenuItem _chooseSharedFolder = new("Choose shared folder...");
    private readonly ToolStripMenuItem _startWithWindows = new("Start with Windows");
    private readonly ToolStripMenuItem _restart = new("Restart Companion");
    private DesktopSession? _session;
    private bool _changing;
    private bool _refreshing;
    private bool _readingStartup;
    private bool _endingSession;
    public int ExitCode { get; private set; }

    public TrayApplication(ApplicationPaths paths, bool verbose)
    {
        (_paths, _verbose) = (paths, verbose);
        _log = new(Path.Combine(paths.DataDirectory, "logs"));
        if (!Program.IsIsolated) _startup = StartupRegistration.ForCurrentUser(Environment.ProcessPath!);
        _menu.Items.AddRange([
            _runtime, _collection, _syncStatus, _lastSuccess, new ToolStripSeparator(),
            _dashboard, _sync, _chooseSharedFolder, _settings, _startWithWindows,
            new ToolStripMenuItem("Diagnostics", null, async (_, _) => await DiagnoseAsync()), new ToolStripSeparator(),
            _restart, new ToolStripMenuItem("Exit", null, async (_, _) => await ChangeSessionAsync(restart: false))
        ]);
        _dashboard.Click += async (_, _) => await OpenAsync(settings: false);
        _settings.Click += async (_, _) => await OpenAsync(settings: true);
        _sync.Click += async (_, _) => await SynchronizeAsync();
        _chooseSharedFolder.Click += async (_, _) => await ChooseSharedFolderAsync();
        _restart.Click += async (_, _) => await ChangeSessionAsync(restart: true);
        _startWithWindows.Enabled = false;
        if (_startup is null) _startWithWindows.Text = "Start with Windows (unavailable for isolated data)";
        _startWithWindows.Click += async (_, _) => await ReadStartupAsync(toggle: true);
        _menu.Opening += async (_, _) => await ReadStartupAsync(toggle: false);
        _tray = new NotifyIcon { Icon = _icon, Text = Title, ContextMenuStrip = _menu, Visible = true };
        _tray.MouseDoubleClick += async (_, e) => { if (e.Button == MouseButtons.Left) await OpenAsync(settings: false); };
        _refresh.Tick += async (_, _) => await RefreshAsync();
        _ = _dispatch.Handle;
        _sessionWindow = new(() =>
        {
            _endingSession = true;
            _dispatch.BeginInvoke(async () => await ChangeSessionAsync(restart: false));
        });
        SetAvailability(ready: false, canSynchronize: false);
        _dispatch.BeginInvoke(StartSession);
    }

    private async void StartSession()
    {
        DesktopSession session = new(_paths, _log, _verbose);
        _session = session;
        DisplayLifecycle("Starting");
        _refresh.Start();
        try
        {
            await session.Completion;
            if (!_changing && _session == session) DisplayLifecycle("Stopped");
        }
        catch (CompanionHostInUseException exception)
        {
            if (_changing || _session != session) return;
            ExitCode = 1;
            Notice(exception.Message, MessageBoxIcon.Information);
            ExitThread();
        }
        catch (Exception exception)
        {
            if (_changing || _session != session) return;
            ShowRuntimeFailure(exception);
        }
    }

    private async Task ChangeSessionAsync(bool restart)
    {
        if (_changing) return;
        _changing = true;
        _refresh.Stop();
        DesktopSession? session = _session;
        if (session is not null && !session.Completion.IsCompletedSuccessfully && ExitCode == 0)
        {
            DisplayLifecycle("Stopping");
            try { await session.StopAsync(); }
            catch (Exception exception)
            {
                _changing = false;
                ShowRuntimeFailure(exception);
                return;
            }
        }
        else if (restart && session?.Completion.IsFaulted == true)
        {
            _changing = false;
            return;
        }
        session?.Dispose();
        _session = null;
        _changing = false;
        if (restart && !_endingSession)
            StartSession();
        else
            ExitThread();
    }

    private async Task RefreshAsync()
    {
        DesktopSession? session = _session;
        if (_changing || _refreshing || session?.Current is not { } controls) return;
        _refreshing = true;
        try
        {
            TrayStatus status = await Task.Run(controls.Read);
            if (_changing || session != _session || session.Current is null) return;
            _runtime.Text = status.Runtime + (_log.Unavailable ? " (logs unavailable)" : "");
            _collection.Text = status.Collection;
            _syncStatus.Text = status.Synchronization;
            _lastSuccess.Text = status.LastSuccess is { } time ? $"Last successful sync: {time.ToLocalTime():g}" : "No successful sync this session";
            string tooltip = $"Artisan Logbook | {(status.Runtime == "Running" ? status.Synchronization : status.Runtime)}";
            _tray.Text = tooltip.Length > 63 ? tooltip[..63] : tooltip;
            SetAvailability(ready: true, status.CanSynchronize);
        }
        catch (Exception exception)
        {
            if (!_changing && session == _session)
            {
                _log.Record(LogLevel.Warning, nameof(TrayApplication), new(1, "StatusUnavailable"), exception);
                DisplayLifecycle("Runtime status unavailable");
                _restart.Enabled = true;
            }
        }
        finally { _refreshing = false; }
    }

    private async Task OpenAsync(bool settings)
    {
        if (_changing || _session?.Current is not { } controls) return;
        await RunActionAsync(() => Open(controls.BrowserTarget(settings).AbsoluteUri), "Could not open the Companion in your browser.");
    }

    private async Task SynchronizeAsync()
    {
        if (_changing || _session?.Current is not { } controls) return;
        await RunActionAsync(controls.Synchronize, "Could not request synchronization.",
            () => Notice("Synchronization requested. The scheduler will run it when eligible.", MessageBoxIcon.Information));
    }

    private async Task ChooseSharedFolderAsync()
    {
        if (_changing || _session?.Current is not { } controls) return;
        using FolderBrowserDialog picker = new()
        {
            Description = "Select a shared folder. External sync apps must be configured separately; Companion confirms local publication only.",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = true
        };
        if (picker.ShowDialog() != DialogResult.OK) return;
        string selectedDirectory = picker.SelectedPath;
        bool confirmReplacement = false;
        if (!await RunActionAsync(
            () => confirmReplacement = controls.RequiresSharedDirectoryReplacementConfirmation(selectedDirectory),
            "Could not check whether the shared folder is safe to replace."))
            return;
        if (confirmReplacement && MessageBox.Show(
            "Shared-folder synchronization is enabled. Replacing its destination will redirect future publication and may supersede an in-progress cycle. Previous checkpoints will be retained. Continue?",
            "Replace active synchronization destination?",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Warning,
            MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return;

        bool activeDestination = false;
        await RunActionAsync(() => activeDestination =
                controls.ConfigureSharedDirectory(selectedDirectory, confirmReplacement),
            "Could not configure the shared folder.",
            () => Notice(activeDestination && confirmReplacement
                ? "The active shared-folder destination was replaced. Any in-progress cycle may have been superseded; previous checkpoints were retained. Companion confirms publication only, not replication by an external sync app."
                : activeDestination
                    ? "This shared folder is already the active synchronization destination. Companion confirms publication only, not replication by an external sync app."
                    : "Shared folder configured but not activated. Choose Shared folder in Synchronization settings to use it. If another sync app manages this folder, configure that app separately; Companion cannot confirm its replication.",
                MessageBoxIcon.Information));
    }

    private Task DiagnoseAsync() => RunActionAsync(() =>
    {
        Directory.CreateDirectory(_log.DirectoryPath);
        Open(_log.DirectoryPath);
    }, "Could not open the local diagnostic folder.");

    private async Task<bool> RunActionAsync(Action action, string failure, Action? success = null)
    {
        try
        {
            await Task.Run(action);
            if (!_changing && _session is not null) success?.Invoke();
            return true;
        }
        catch (SynchronizationRequestException exception)
        {
            Notice(exception.Message, MessageBoxIcon.Warning);
            return false;
        }
        catch (Exception exception)
        {
            _log.Record(LogLevel.Warning, nameof(TrayApplication), new(2, "TrayActionFailed"), exception);
            Notice($"{failure} ({exception.GetType().Name})", MessageBoxIcon.Error);
            return false;
        }
    }

    private async Task ReadStartupAsync(bool toggle)
    {
        if (_startup is null || _readingStartup) return;
        _readingStartup = true;
        _startWithWindows.Enabled = false;
        try
        {
            StartupState state = await Task.Run(() =>
            {
                if (toggle) _startup.SetEnabled(_startup.Read() == StartupState.Off);
                return _startup.Read();
            });
            if (_dispatch.IsDisposed) return;
            _startWithWindows.Checked = state != StartupState.Off;
            _startWithWindows.Text = state == StartupState.OtherPath
                ? "Start with Windows (registered at another path)" : "Start with Windows";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException or InvalidOperationException)
        {
            if (_dispatch.IsDisposed) return;
            _startWithWindows.Text = "Start with Windows (registration unavailable)";
            _startWithWindows.Checked = false;
            _log.Record(LogLevel.Warning, nameof(TrayApplication), new(3, "StartupRegistrationFailed"), exception);
            if (toggle) Notice("Could not change Windows Startup registration. Reopen the menu to check the current registration.", MessageBoxIcon.Error);
        }
        finally
        {
            _readingStartup = false;
            if (!_dispatch.IsDisposed) _startWithWindows.Enabled = true;
        }
    }

    private void ShowRuntimeFailure(Exception exception)
    {
        if (ExitCode != 0) return;
        ExitCode = 1;
        DisplayLifecycle("Runtime failed");
        _refresh.Stop();
        string detail = exception is CompanionSettingsException ? "Check settings.json in the Companion data directory."
            : "Check Diagnostics and close any other Companion command using this history database.";
        Notice($"The Companion could not start or shut down safely. {detail} ({exception.GetType().Name})",
            MessageBoxIcon.Error);
        if (_endingSession) ExitThread();
    }

    private void DisplayLifecycle(string state)
    {
        _runtime.Text = state;
        _tray.Text = $"Artisan Logbook | {state}";
        _collection.Text = _syncStatus.Text = _lastSuccess.Text = "";
        SetAvailability(ready: false, canSynchronize: false);
    }

    private void SetAvailability(bool ready, bool canSynchronize)
    {
        _dashboard.Enabled = _settings.Enabled = _restart.Enabled = ready;
        _chooseSharedFolder.Enabled = ready;
        _sync.Enabled = canSynchronize;
        foreach (ToolStripMenuItem item in new[] { _collection, _syncStatus, _lastSuccess })
            item.Visible = ready;
    }

    private void Notice(string text, MessageBoxIcon icon)
    {
        if (!_endingSession && !_dispatch.IsDisposed) MessageBox.Show(text, Title, MessageBoxButtons.OK, icon);
    }

    private static void Open(string target) => Process.Start(new ProcessStartInfo(target) { UseShellExecute = true })?.Dispose();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _tray.Visible = false;
            _tray.Dispose();
            _refresh.Dispose();
            _menu.Dispose();
            _icon.Dispose();
            _sessionWindow.DestroyHandle();
            _dispatch.Dispose();
            _session?.Dispose();
            _log.Dispose();
        }
        base.Dispose(disposing);
    }

    private static Icon CreateJournalIcon()
    {
        using Bitmap bitmap = new(32, 32);
        using Graphics graphics = Graphics.FromImage(bitmap);
        using SolidBrush cover = new(Color.FromArgb(21, 97, 91));
        using SolidBrush pages = new(Color.FromArgb(251, 226, 164));
        using Pen ink = new(Color.FromArgb(91, 62, 38), 1.5f);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.FillRectangle(cover, 4, 2, 24, 28);
        graphics.FillRectangle(pages, 9, 5, 16, 22);
        graphics.DrawLine(ink, 12, 12, 22, 12);
        graphics.DrawLine(ink, 12, 16, 22, 16);
        graphics.DrawLine(ink, 12, 20, 19, 20);
        IntPtr handle = bitmap.GetHicon();
        try { return (Icon)Icon.FromHandle(handle).Clone(); }
        finally { DestroyIcon(handle); }
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyIcon(IntPtr handle);

    private sealed class SessionWindow : NativeWindow
    {
        private readonly Action _endSession;
        private bool _requested;

        public SessionWindow(Action endSession)
        {
            _endSession = endSession;
            CreateHandle(new CreateParams { Caption = Title });
        }

        protected override void WndProc(ref Message message)
        {
            const int queryEndSession = 0x0011;
            if (message.Msg != queryEndSession)
            {
                base.WndProc(ref message);
                return;
            }
            // Let C10 drain asynchronously. Windows can continue once this window is gone, or the
            // user can retry sign-out; forced shutdown can bypass application cleanup.
            message.Result = IntPtr.Zero;
            if (_requested) return;
            _requested = true;
            _endSession();
        }
    }
}
