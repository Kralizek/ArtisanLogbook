namespace ArtisanLogbook.RemoteStorage;

/// <summary>
/// Stores objects as files below an existing, trusted directory (a local folder, removable drive or a folder that
/// another tool replicates). Objects are written to a temporary file in the destination folder, flushed and then
/// renamed without replacement, which is atomic on local NTFS, ext4, APFS and similar file systems. Consumers ignore
/// temporary names, so an interrupted copy is never visible as a completed object.
/// </summary>
public sealed class LocalDirectoryStorage : ISyncStorage
{
    private const string TemporaryPrefix = ".tmp-";
    private const int BufferSize = 81920;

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
            if (path is null || !Directory.Exists(path))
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
            FileInfo file = new(path);
            if (!file.Exists)
                return null;
            if (IsLink(file))
                throw new InvalidDataException($"Storage object '{key}' is a link and is not followed.");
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
            try
            {
                // Never replaces: Unix uses link()/unlink() (or rename after an existence check where hard links are
                // unsupported) and Windows uses MoveFileEx without MOVEFILE_REPLACE_EXISTING.
                File.Move(temporary, destination, overwrite: false);
                return PublishOutcome.Created;
            }
            catch (IOException) when (Exists(destination))
            {
                return PublishOutcome.AlreadyExists;
            }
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
        DirectoryInfo root = new(Root);
        if (!root.Exists)
            throw new StorageUnavailableException("The synchronization directory does not exist or is unavailable.")
            {
                Kind = StorageFailureKind.RootUnavailable
            };
        return Root;
    }

    private string? ResolveFolder(IEnumerable<string> segments, bool create)
    {
        string current = RequireRoot();
        foreach (string segment in segments)
        {
            if (!StorageKey.IsValidSegment(segment))
                throw new ArgumentException("A storage key segment contains unsupported characters.", nameof(segments));
            current = Path.Combine(current, segment);
            DirectoryInfo directory = new(current);
            if (directory.Exists)
            {
                if (IsLink(directory))
                    throw new InvalidDataException("A synchronization storage folder is a link and is not followed.");
                continue;
            }
            if (File.Exists(current))
                throw new InvalidDataException("A synchronization storage folder name is occupied by a file.");
            if (!create)
                return null;
            Directory.CreateDirectory(current);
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
}
