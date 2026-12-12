using Microsoft.Identity.Client;
using Microsoft.Identity.Client.Extensions.Msal;

namespace ArtisanLogbook.RemoteStorage.OneDrive;

/// <summary>Persists the MSAL token cache (which holds refresh tokens) for <see cref="OneDriveAuthentication"/>.</summary>
public interface IOneDriveTokenCache
{
    /// <summary>
    /// Attaches persistence to the MSAL cache. Throws <see cref="OneDriveException"/> with
    /// <see cref="OneDriveFailure.SecureStorageUnavailable"/> before anything is written when secure storage is
    /// unavailable.
    /// </summary>
    Task RegisterAsync(ITokenCache cache, CancellationToken cancellationToken);
}

/// <summary>
/// Platform-protected MSAL token cache from Microsoft.Identity.Client.Extensions.Msal: DPAPI (current user) on
/// Windows, the login Keychain on macOS and the Secret Service keyring (libsecret) on Linux. There is deliberately no
/// plaintext fallback: when the platform store cannot be verified, registration fails and nothing is persisted.
/// </summary>
public sealed class OneDriveTokenCache(string directory) : IOneDriveTokenCache
{
    public const string CacheFileName = "msal-token-cache.bin";
    private const string KeychainService = "ArtisanLogbook.Companion.OneDrive";
    private const string KeychainAccount = "MSALCache";
    private const string LinuxSchema = "io.github.kralizek.artisanlogbook.onedrive";

    public string Directory { get; } = Path.GetFullPath(directory);

    public async Task RegisterAsync(ITokenCache cache, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(cache);
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            CreatePrivateDirectory(Directory);
            StorageCreationProperties properties = new StorageCreationPropertiesBuilder(CacheFileName, Directory)
                .WithMacKeyChain(KeychainService, KeychainAccount)
                .WithLinuxKeyring(LinuxSchema, MsalCacheHelper.LinuxKeyRingDefaultCollection,
                    "Artisan Logbook OneDrive credentials",
                    new KeyValuePair<string, string>("Version", "1"),
                    new KeyValuePair<string, string>("Product", "ArtisanLogbook.Companion"))
                .Build();
            MsalCacheHelper helper = await MsalCacheHelper.CreateAsync(properties).ConfigureAwait(false);
            helper.VerifyPersistence();
            helper.RegisterCache(cache);
        }
        catch (Exception exception) when (exception is MsalCachePersistenceException or PlatformNotSupportedException
            or DllNotFoundException or EntryPointNotFoundException or TypeInitializationException
            or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            throw new OneDriveException(OneDriveFailure.SecureStorageUnavailable,
                "Secure credential storage is unavailable on this system (" + exception.GetType().Name + "). " +
                "OneDrive sign-in requires DPAPI on Windows, the Keychain on macOS or an unlocked Secret Service " +
                "keyring (libsecret) on Linux. No credentials were stored.", exception);
        }
    }

    internal static void CreatePrivateDirectory(string directory)
    {
        if (OperatingSystem.IsWindows())
            System.IO.Directory.CreateDirectory(directory);
        else
            System.IO.Directory.CreateDirectory(directory,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }
}
