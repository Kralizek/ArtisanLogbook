using System.Text.Json;
using System.Text.Json.Serialization;

namespace ArtisanLogbook.RemoteStorage.OneDrive;

/// <summary>
/// Non-secret description of one OneDrive synchronization location: the public-client application, the signed-in
/// account, its drive and the application's app folder. It never contains tokens.
/// </summary>
public sealed record OneDriveConnection
{
    public const int CurrentVersion = 1;

    /// <summary>
    /// Public application (client) ID of the official Artisan Logbook Companion registration: personal Microsoft
    /// accounts, public client, <c>http://localhost</c> redirect, both delegated file permissions. Not a secret.
    /// </summary>
    public const string DefaultClientId = "3747fa47-7ce5-44a3-9a7d-2f3bc9774b1a";

    /// <summary>Folder below the app folder that holds the synchronization layout.</summary>
    public const string DefaultCollection = "sync";

    public int Version { get; init; } = CurrentVersion;

    /// <summary>Microsoft Entra application (client) ID; public configuration, not a secret.</summary>
    public required string ClientId { get; init; }

    /// <summary>MSAL home account identifier (object ID and tenant). Stable for the Microsoft account.</summary>
    public required string AccountId { get; init; }

    /// <summary>Sign-in name shown for diagnostics only; it can change and is never part of the identity.</summary>
    public string? Username { get; init; }

    public required string DriveId { get; init; }

    /// <summary>Item ID of the application's special app folder (approot).</summary>
    public required string AppFolderId { get; init; }

    public string Collection { get; init; } = DefaultCollection;

    /// <summary>
    /// The authorized permission. Connections saved before the field existed load as <see cref="OneDriveAccessMode.AppFolder"/>.
    /// It is deliberately excluded from <see cref="LocationIdentity"/>: re-authorizing the same account, drive and app
    /// folder with another mode keeps the synchronized collection and its checkpoints.
    /// </summary>
    public OneDriveAccessMode AccessMode { get; init; } = OneDriveAccessMode.AppFolder;

    /// <summary>
    /// Stable, provider-qualified identity for the C08 namespace binding. It is derived from immutable identifiers,
    /// so different applications, accounts, drives or app folders never share local checkpoint state.
    /// </summary>
    [JsonIgnore]
    public string LocationIdentity =>
        $"onedrive:v1;client={ClientId.ToLowerInvariant()};account={AccountId};drive={DriveId};root={AppFolderId};collection={Collection}";

    public static bool IsValidClientId(string? clientId) =>
        Guid.TryParseExact(clientId, "D", out Guid parsed) && parsed != Guid.Empty;
}

/// <summary>Persists the non-secret <see cref="OneDriveConnection"/> as JSON in the application data directory.</summary>
public sealed class OneDriveConnectionStore(string directory)
{
    public const string FileName = "connection.json";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter<OneDriveAccessMode>(allowIntegerValues: false) }
    };

    public string Directory { get; } = Path.GetFullPath(directory);

    public string FilePath => Path.Combine(Directory, FileName);

    public OneDriveConnection? Load()
    {
        if (!File.Exists(FilePath))
            return null;
        OneDriveConnection? connection;
        try
        {
            connection = JsonSerializer.Deserialize<OneDriveConnection>(File.ReadAllBytes(FilePath), Json);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("The OneDrive connection configuration is unreadable; sign out and sign in again.", exception);
        }
        if (connection is null || connection.Version != OneDriveConnection.CurrentVersion
            || !OneDriveConnection.IsValidClientId(connection.ClientId)
            || string.IsNullOrWhiteSpace(connection.AccountId) || string.IsNullOrWhiteSpace(connection.DriveId)
            || string.IsNullOrWhiteSpace(connection.AppFolderId) || !StorageKey.IsValidSegment(connection.Collection)
            || !Enum.IsDefined(connection.AccessMode))
            throw new InvalidDataException("The OneDrive connection configuration is invalid; sign out and sign in again.");
        return connection;
    }

    public void Save(OneDriveConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        OneDriveTokenCache.CreatePrivateDirectory(Directory);
        string temporary = Path.Combine(Directory, $".{FileName}.{Guid.NewGuid():N}.tmp");
        File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(connection, Json));
        File.Move(temporary, FilePath, overwrite: true);
    }

    public bool Delete()
    {
        if (!File.Exists(FilePath))
            return false;
        File.Delete(FilePath);
        return true;
    }
}
