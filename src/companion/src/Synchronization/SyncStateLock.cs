namespace ArtisanLogbook.Synchronization;

/// <summary>
/// An exclusive, process-wide lock over one installation's synchronization state. It is an OS file lock that is
/// released when the process exits, so a crash never leaves a stale lock. It does not coordinate other devices.
/// </summary>
internal sealed class SyncStateLock : IDisposable
{
    public const string FileName = "synchronization.lock";
    private readonly FileStream _file;

    private SyncStateLock(FileStream file) => _file = file;

    public static SyncStateLock Acquire(string directory)
    {
        Directory.CreateDirectory(directory);
        FileStreamOptions options = new()
        {
            Mode = FileMode.OpenOrCreate,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try
        {
            return new SyncStateLock(new FileStream(Path.Combine(directory, FileName), options));
        }
        catch (IOException exception) when (exception is not FileNotFoundException and not DirectoryNotFoundException)
        {
            throw new SynchronizationBusyException(exception);
        }
    }

    public void Dispose() => _file.Dispose();
}
