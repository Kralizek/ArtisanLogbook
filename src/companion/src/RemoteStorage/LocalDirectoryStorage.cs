using System.ComponentModel;
using System.Runtime.InteropServices;

namespace ArtisanLogbook.RemoteStorage;

/// <summary>
/// Stores objects as files below an existing, trusted directory (a local folder, removable drive or a folder that
/// another tool replicates). Objects are written to a temporary file in the destination folder, flushed and then
/// published with an atomic no-replace operation. Consumers ignore temporary names, so an interrupted copy is never
/// visible as a completed object.
/// </summary>
public sealed class LocalDirectoryStorage : ISyncStorage
{
    private const string TemporaryPrefix = ".tmp-";
    private const int BufferSize = 81920;
    private const int AtCurrentWorkingDirectory = -100;
    private const uint RenameNoReplace = 1;
    private const uint RenameExclusiveFlag = 4;

    public LocalDirectoryStorage(string rootDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        Root = Path.GetFullPath(rootDirectory);
    }

    public string Root { get; }

    public Task<IReadOnlyList<StorageEntry>> ListAsync(StorageKey? folder, CancellationToken cancellationToken) =>
        Guard(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            string? path = folder is null ? RequireRoot() : ResolveFolder(folder.Segments, create: false);
            if (path is null)
                return (IReadOnlyList<StorageEntry>)[];
            List<StorageEntry> entries = [];
            foreach (FileSystemInfo entry in new DirectoryInfo(path).EnumerateFileSystemInfos())
            {
                cancellationToken.ThrowIfCancellationRequested();
                // Temporary, hidden, oddly named and linked entries are never part of the published collection.
                if (!StorageKey.IsValidSegment(entry.Name) || IsLink(entry))
                    continue;
                entries.Add(entry is FileInfo file
                    ? new StorageEntry(entry.Name, false, file.Length)
                    : new StorageEntry(entry.Name, true, null));
            }
            return entries;
        });

    public Task<Stream?> OpenReadAsync(StorageKey key, CancellationToken cancellationToken) =>
        Guard(() =>
        {
            ArgumentNullException.ThrowIfNull(key);
            cancellationToken.ThrowIfCancellationRequested();
            string? folder = ResolveFolder(key.Segments.Take(key.Segments.Count - 1), create: false);
            if (folder is null)
                return null;
            string path = Path.Combine(folder, key.Name);
            FileAttributes? attributes = TryGetAttributes(path);
            if (attributes is null)
                return null;
            FileInfo file = new(path);
            if (IsLink(file))
                throw new InvalidDataException($"Storage object '{key}' is a link and is not followed.");
            if (attributes.Value.HasFlag(FileAttributes.Directory))
                throw new InvalidDataException($"Storage object '{key}' is a directory, not a file.");
            return (Stream?)new FileStream(path, new FileStreamOptions
            {
                Mode = FileMode.Open,
                Access = FileAccess.Read,
                Share = FileShare.Read,
                Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
                BufferSize = BufferSize
            });
        });

    public async Task<PublishOutcome> PublishIfAbsentAsync(StorageKey key, Stream content, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(content);
        cancellationToken.ThrowIfCancellationRequested();
        string folder = await Guard(() => ResolveFolder(key.Segments.Take(key.Segments.Count - 1), create: true)!)
            .ConfigureAwait(false);
        string destination = Path.Combine(folder, key.Name);
        string temporary = Path.Combine(folder, $"{TemporaryPrefix}{Guid.NewGuid():N}");
        try
        {
            if (Exists(destination))
                return PublishOutcome.AlreadyExists;
            FileStreamOptions options = new()
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                Options = FileOptions.Asynchronous,
                BufferSize = BufferSize
            };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using (FileStream output = new(temporary, options))
            {
                await content.CopyToAsync(output, BufferSize, cancellationToken).ConfigureAwait(false);
                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                output.Flush(flushToDisk: true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            return MoveNoReplace(temporary, destination);
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException
            && exception is not StorageUnavailableException)
        {
            throw Unavailable(exception);
        }
        finally
        {
            TryDelete(temporary);
        }
    }

    private string RequireRoot()
    {
        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(Root);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            throw RootUnavailable(exception);
        }
        if (!attributes.HasFlag(FileAttributes.Directory))
            throw RootUnavailable();
        if (attributes.HasFlag(FileAttributes.ReparsePoint) || new DirectoryInfo(Root).LinkTarget is not null)
            throw new InvalidDataException("The synchronization directory is a link and is not followed.");
        return Root;
    }

    private static FileAttributes? TryGetAttributes(string path)
    {
        try
        {
            return File.GetAttributes(path);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private static StorageUnavailableException RootUnavailable(Exception? exception = null) =>
        new("The synchronization directory does not exist or is unavailable.", exception)
        {
            Kind = StorageFailureKind.RootUnavailable
        };

    private string? ResolveFolder(IEnumerable<string> segments, bool create)
    {
        string current = RequireRoot();
        foreach (string segment in segments)
        {
            if (!StorageKey.IsValidSegment(segment))
                throw new ArgumentException("A storage key segment contains unsupported characters.", nameof(segments));
            current = Path.Combine(current, segment);
            DirectoryInfo directory = new(current);
            FileAttributes? attributes = TryGetAttributes(current);
            if (attributes is null)
            {
                if (!create)
                    return null;
                Directory.CreateDirectory(current);
                attributes = File.GetAttributes(current);
            }
            if (IsLink(directory))
                throw new InvalidDataException("A synchronization storage folder is a link and is not followed.");
            if (!attributes.Value.HasFlag(FileAttributes.Directory))
                throw new InvalidDataException("A synchronization storage folder name is occupied by a file.");
        }
        // Segments cannot contain separators or traverse upwards; this is defense in depth.
        string relative = Path.GetRelativePath(Root, current);
        if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative))
            throw new InvalidDataException("A storage key escaped the synchronization directory.");
        return current;
    }

    private static bool Exists(string path)
    {
        FileInfo file = new(path);
        if (file.Exists || Directory.Exists(path))
            return true;
        // A dangling link still occupies the name.
        return file.LinkTarget is not null;
    }

    private static PublishOutcome MoveNoReplace(string source, string destination)
    {
        // File.Move can implement Unix no-overwrite as a racy existence check followed by rename.
        int error;
        if (OperatingSystem.IsWindows())
        {
            if (MoveFileWindows(source, destination))
                return PublishOutcome.Created;
            error = Marshal.GetLastPInvokeError();
            if (error is 80 or 183)
                return PublishOutcome.AlreadyExists;
        }
        else if (OperatingSystem.IsLinux())
        {
            if (RenameAt2(AtCurrentWorkingDirectory, source, AtCurrentWorkingDirectory, destination, RenameNoReplace) == 0)
                return PublishOutcome.Created;
            error = Marshal.GetLastPInvokeError();
            if (error == 17)
                return PublishOutcome.AlreadyExists;
            if (IsAtomicPublicationUnsupported(error))
                return LinkNoReplace(source, destination);
        }
        else if (OperatingSystem.IsMacOS())
        {
            if (RenamexNp(source, destination, RenameExclusiveFlag) == 0)
                return PublishOutcome.Created;
            error = Marshal.GetLastPInvokeError();
            if (error == 17)
                return PublishOutcome.AlreadyExists;
            if (IsAtomicPublicationUnsupported(error))
                return LinkNoReplace(source, destination);
        }
        else
        {
            throw AtomicPublicationUnsupported();
        }

        throw PublicationFailure(error);
    }

    private static PublishOutcome LinkNoReplace(string source, string destination)
    {
        if (Link(source, destination) == 0)
            return PublishOutcome.Created;
        int error = Marshal.GetLastPInvokeError();
        if (error == 17)
            return PublishOutcome.AlreadyExists;
        throw PublicationFailure(error);
    }

    private static IOException PublicationFailure(int error)
    {
        if (IsAtomicPublicationUnsupported(error))
            return AtomicPublicationUnsupported();
        if (IsPermissionDenied(error))
            return new StorageUnavailableException("The synchronization directory denied object publication.")
            {
                Kind = StorageFailureKind.PermissionDenied
            };
        return new IOException($"Atomic object publication failed with operating-system error {error}.",
            new Win32Exception(error));
    }

    private static StorageUnavailableException AtomicPublicationUnsupported() =>
        new("The synchronization filesystem does not support atomic non-overwriting publication.")
        {
            Kind = StorageFailureKind.Rejected
        };

    private static bool IsAtomicPublicationUnsupported(int error) =>
        OperatingSystem.IsWindows() ? error is 1 or 50
            : OperatingSystem.IsLinux() ? error is 22 or 38 or 95
            : OperatingSystem.IsMacOS() && error is 22 or 45;

    private static bool IsPermissionDenied(int error) =>
        OperatingSystem.IsWindows() ? error == 5 : error is 1 or 13;

    private static bool IsLink(FileSystemInfo entry) =>
        entry.LinkTarget is not null || entry.Attributes.HasFlag(FileAttributes.ReparsePoint);

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static Task<T> Guard<T>(Func<T> operation)
    {
        try
        {
            return Task.FromResult(operation());
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException
            && exception is not StorageUnavailableException)
        {
            throw Unavailable(exception);
        }
    }

    private static StorageUnavailableException Unavailable(Exception exception) =>
        new($"The synchronization directory could not be accessed: {exception.GetType().Name}.", exception)
        {
            Kind = exception is UnauthorizedAccessException ? StorageFailureKind.PermissionDenied : StorageFailureKind.Unavailable
        };

    // LibraryImport requires enabling unsafe code for this assembly.
#pragma warning disable SYSLIB1054
    [DllImport("kernel32.dll", EntryPoint = "MoveFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileWindows(string existingFileName, string newFileName);

    [DllImport("libc", EntryPoint = "renameat2", SetLastError = true)]
    private static extern int RenameAt2(int oldDirectory, [MarshalAs(UnmanagedType.LPUTF8Str)] string oldPath,
        int newDirectory, [MarshalAs(UnmanagedType.LPUTF8Str)] string newPath, uint flags);

    [DllImport("libc", EntryPoint = "renamex_np", SetLastError = true)]
    private static extern int RenamexNp([MarshalAs(UnmanagedType.LPUTF8Str)] string oldPath,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string newPath, uint flags);

    [DllImport("libc", EntryPoint = "link", SetLastError = true)]
    private static extern int Link([MarshalAs(UnmanagedType.LPUTF8Str)] string oldPath,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string newPath);
#pragma warning restore SYSLIB1054
}
