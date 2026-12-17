using ArtisanLogbook.Runtime;

namespace ArtisanLogbook.Desktop;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args is ["--verify-package"])
            return VerifyPackageAsync().GetAwaiter().GetResult();

        try
        {
            ApplicationConfiguration.Initialize();
            if (args is not ([] or ["--verbose"]))
                throw new ArgumentException("The desktop app accepts only --verbose. Use artisanlogbook for CLI commands.");
            // Deny deletion while the interactive executable is in use, including between runtime restarts.
            using FileStream executable = File.OpenRead(Environment.ProcessPath!);
            ApplicationPaths paths = ApplicationPaths.ForCurrentUser();
            using var tray = new TrayApplication(paths, args.Length != 0);
            Application.Run(tray);
            return tray.ExitCode;
        }
        catch (Exception exception)
        {
            MessageBox.Show(exception is ArgumentException ? exception.Message :
                $"The Companion desktop shell could not open ({exception.GetType().Name}).",
                "Artisan Logbook Companion", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }

    internal static bool IsIsolated => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ARTISAN_LOGBOOK_DATA_DIRECTORY"));

    private static async Task<int> VerifyPackageAsync()
    {
        try
        {
            if (!IsIsolated) return 1;
            ApplicationPaths paths = ApplicationPaths.ForCurrentUser();
            if (Directory.Exists(paths.DataDirectory) && Directory.EnumerateFileSystemEntries(paths.DataDirectory).Any())
                return 1;
            using var log = new DesktopLog(Path.Combine(paths.DataDirectory, "logs"));
            using var session = new DesktopSession(paths, log, verbose: false);
            try
            {
                DesktopSession.Controls controls = await session.WaitUntilReadyAsync();
                using var handler = new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false };
                using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
                string page = await client.GetStringAsync(controls.BrowserTarget(settings: true));
                return page.Contains("id=\"root\"", StringComparison.Ordinal) ? 0 : 1;
            }
            finally
            {
                await session.StopAsync();
            }
        }
        catch (Exception)
        {
            // The caller observes a non-zero exit; any host startup failure is also in the isolated log.
            return 1;
        }
    }
}
