namespace ArtisanLogbook.Synchronization;

/// <summary>
/// An exclusive, process-wide lock over one installation's synchronization state. It is an OS file lock that is
/// released when the process exits, so a crash never leaves a stale lock. It does not coordinate other devices.
/// </summary>
/// <remarks>
/// It is also the installation's connection boundary: reading a storage connection, authenticating for it and changing
/// or removing it happen while it is held, so a cycle never starts with a connection that is being replaced. It is not
/// reentrant; pass a held lock to <see cref="SynchronizationService.SynchronizeAsync(SynchronizationStateLock, CancellationToken)"/>
/// instead of acquiring it again.
/// </remarks>
public sealed class SynchronizationStateLock : IDisposable
{
    public const string FileName = "synchronization.lock";
    private readonly FileStream _file;
    private bool _released;

    private SynchronizationStateLock(FileStream file, string directory)
    {
        _file = file;
        Directory = directory;
    }

    /// <summary>The full path of the state directory this lock protects.</summary>
    public string Directory { get; }

    public bool IsHeld => !_released;

    internal static SynchronizationStateLock Acquire(string directory)
    {
        System.IO.Directory.CreateDirectory(directory);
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
            return new SynchronizationStateLock(new FileStream(Path.Combine(directory, FileName), options), directory);
        }
        catch (IOException exception) when (exception is not FileNotFoundException and not DirectoryNotFoundException)
        {
            throw new SynchronizationBusyException(exception);
        }
    }

    public void Dispose()
    {
        _released = true;
        _file.Dispose();
    }
}
