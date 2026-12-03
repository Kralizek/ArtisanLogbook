using ArtisanLogbook.HistoryExchange;

namespace ArtisanLogbook.Cli;

internal static class HistoryBundleFile
{
    public static void WriteAtomically(string destination, Action<Stream> write, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string temporary = Path.Combine(Path.GetDirectoryName(destination)!, $".alhistory-{Guid.NewGuid():N}.tmp");
        bool created = false;
        try
        {
            FileStreamOptions options = new() { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

            using (FileStream output = new(temporary, options))
            {
                created = true;
                write(output);
                cancellationToken.ThrowIfCancellationRequested();
                output.Flush(flushToDisk: true);
            }
            bool replace = CanReplace(destination);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, destination, overwrite: replace);
            created = false;
        }
        finally
        {
            if (created)
                File.Delete(temporary);
        }
    }

    private static bool CanReplace(string destination)
    {
        try
        {
            using FileStream existing = File.OpenRead(destination);
            if (!HistoryBundle.HasCurrentVersionSignature(existing))
                throw new IOException("The export destination exists and is not a v1 ZIP history archive. Choose a new file.");
            return true;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
    }
}
