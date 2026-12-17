using Microsoft.Win32;

namespace ArtisanLogbook.Desktop;

internal enum StartupState { Off, Registered, OtherPath }

internal sealed class StartupRegistration(string executable, Func<string?> read, Action<string?> write)
{
    private string Command => $"\"{executable}\"";

    public StartupState Read() => read() switch
    {
        null => StartupState.Off,
        string value when string.Equals(value, Command, StringComparison.OrdinalIgnoreCase) => StartupState.Registered,
        _ => StartupState.OtherPath
    };

    public void SetEnabled(bool enabled)
    {
        if (enabled && (!Path.IsPathFullyQualified(executable) || Command.Length > 260 || executable.Contains('"')))
            throw new InvalidOperationException("This executable path cannot be registered in Windows Startup.");
        StartupState state = Read();
        if (enabled ? state != StartupState.Registered : state != StartupState.Off)
            write(enabled ? Command : null);
    }

    public static StartupRegistration ForCurrentUser(string executable)
    {
        const string keyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string name = "ArtisanLogbookCompanion";
        return new(executable,
            () =>
            {
                using RegistryKey? key = Registry.CurrentUser.OpenSubKey(keyPath);
                return key?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames)?.ToString();
            },
            value =>
            {
                using RegistryKey key = Registry.CurrentUser.CreateSubKey(keyPath);
                if (value is null) key.DeleteValue(name, throwOnMissingValue: false);
                else key.SetValue(name, value, RegistryValueKind.String);
            });
    }
}
