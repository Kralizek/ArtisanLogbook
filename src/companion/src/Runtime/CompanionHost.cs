using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ArtisanLogbook.Runtime;

public static class CompanionHost
{
    public static WebApplicationBuilder CreateBuilder(ApplicationPaths paths, CompanionRuntimeConfiguration configuration,
        string applicationName, bool requirePreferredPort = false, OneDriveEnvironment? oneDrive = null)
    {
        WebApplicationBuilder builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions
        {
            Args = [],
            ApplicationName = applicationName
        });
        builder.ConfigureCompanionHost(configuration, requirePreferredPort);
        builder.Configuration.AddEnvironmentVariables();
        builder.Logging.AddConfiguration(builder.Configuration.GetSection("Logging"));
        if (oneDrive is not null) builder.Services.AddSingleton(oneDrive);
        builder.Services.AddArtisanLogbookCompanion(paths, configuration);
        return builder;
    }

    // Hold through host disposal. The file stays in place so competing processes always lock the same file.
    // DuckDB still independently protects the database from standalone commands and other data directories.
    public static FileStream AcquireOwnership(ApplicationPaths paths)
    {
        Directory.CreateDirectory(paths.DataDirectory);
        try
        {
            return new FileStream(Path.Combine(paths.DataDirectory, "companion-host.lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException exception) when ((exception.HResult & 0xffff) is 11 or 32 or 33)
        {
            throw new CompanionHostInUseException(exception);
        }
    }
}

public sealed class CompanionHostInUseException(IOException innerException)
    : IOException("The Companion is already running for this data directory, which is locked. Use the existing tray icon, " +
        "or exit the tray application or stop the running serve command and retry. Do not delete the lock file.", innerException);
