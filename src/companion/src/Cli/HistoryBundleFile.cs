using ArtisanLogbook.HistoryExchange;

namespace ArtisanLogbook.Cli;

internal static class HistoryBundleFile
{
    public static void WriteAtomically(string destination, Action<Stream> write)
    {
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
                output.Flush(flushToDisk: true);
            }
            File.Move(temporary, destination, overwrite: CanReplace(destination));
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
                throw new IOException("The export destination exists and is not a v1 history bundle. Choose a new file.");
            return true;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
    }
}
