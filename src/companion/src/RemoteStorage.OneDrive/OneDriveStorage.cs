using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ArtisanLogbook.RemoteStorage.OneDrive;

public sealed record OneDriveStorageOptions
{
    /// <summary>10 MiB: a multiple of 320 KiB as Graph requires, well below the 60 MiB per-request limit.</summary>
    public const int DefaultChunkSize = 32 * ChunkAlignment;

    public const int ChunkAlignment = 320 * 1024;

    public const int MaximumChunkSize = 60 * 1024 * 1024 - ChunkAlignment;

    /// <summary>Drive and app-folder identity recorded at sign-in; a mismatch is reported, never followed.</summary>
    public string? ExpectedDriveId { get; init; }

    public string? ExpectedAppFolderId { get; init; }

    public string Collection { get; init; } = OneDriveConnection.DefaultCollection;

    public int ChunkSize { get; init; } = DefaultChunkSize;

    /// <summary>Attempts per request (including the first) for throttling, 5xx and network failures.</summary>
    public int MaxAttempts { get; init; } = 5;

    /// <summary>Longest single wait honoured (including Retry-After); longer requests fail as throttled.</summary>
    public TimeSpan MaxRetryDelay { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>New upload sessions started after an expired or invalid one, per object.</summary>
    public int MaxSessionRestarts { get; init; } = 2;

    /// <summary>Private directory for staging non-seekable publication content. Defaults to the temp directory.</summary>
    public string? StagingDirectory { get; init; }

    /// <summary>The authorized permission, reported in diagnostics only; it never changes how requests are made.</summary>
    public OneDriveAccessMode? AccessMode { get; init; }

    /// <summary>
    /// Optional observer of sanitized request diagnostics: one entry per Microsoft Graph response, and a detailed entry
    /// (with <see cref="OneDriveRequestDiagnostics.Operation"/> set) for each failure reported to the caller.
    /// </summary>
    public Action<OneDriveRequestDiagnostics>? Diagnostics { get; init; }

    internal Uri GraphBaseAddress { get; init; } = new("https://graph.microsoft.com/v1.0/");

    internal TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    internal Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;
}

/// <summary>The resolved app folder of the signed-in account.</summary>
public sealed record OneDriveAppFolder(string DriveId, string AppFolderId);

/// <summary>
/// C05 Microsoft Graph provider for a personal OneDrive app folder. The app folder is resolved once through
/// <c>/me/drive/special/approot</c>; every later request addresses objects by path relative to the pinned
/// <c>/drives/{drive-id}/items/{app-folder-id}</c>, so the service resolves them inside the verified folder even if the
/// alias changes. The collection folder below it is pinned by ID once observed and is never recreated implicitly.
/// A 404 is reported as an absent object only after the pinned app folder and collection are confirmed intact.
/// Objects are addressed only through validated <see cref="StorageKey"/>s. Publication uses upload sessions with <c>conflictBehavior=fail</c>, so the service, not a prior existence check,
/// guarantees an object is created at most once; an uncommitted session never exposes partial content.
/// Transport failures surface as <see cref="StorageUnavailableException"/> wrapping a <see cref="OneDriveException"/>.
/// </summary>
public sealed partial class OneDriveStorage : ISyncStorage
{
    private const int MaximumErrorBytes = 16 * 1024;
    private const string ItemSelect = "id,name,size,file,folder";

    /// <summary>Safe request properties (never content) attached to a request for failure diagnostics.</summary>
    internal static readonly HttpRequestOptionsKey<string> RequestDescription = new("ArtisanLogbook.OneDrive.Request");

    private readonly HttpClient _http;
    private readonly IOneDriveAccessTokenSource _tokens;
    private readonly OneDriveStorageOptions _options;
    private readonly SemaphoreSlim _rootLock = new(1, 1);
    private readonly HashSet<string> _knownFolders = new(StringComparer.Ordinal);
    private OneDriveAppFolder? _root;
    private string? _collectionId;
    private bool _anchored;

    public OneDriveStorage(HttpClient http, IOneDriveAccessTokenSource tokens, OneDriveStorageOptions? options = null)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _tokens = tokens ?? throw new ArgumentNullException(nameof(tokens));
        _options = options ?? new();
        if (_options.ChunkSize <= 0 || _options.ChunkSize % OneDriveStorageOptions.ChunkAlignment != 0
            || _options.ChunkSize > OneDriveStorageOptions.MaximumChunkSize)
            throw new ArgumentOutOfRangeException(nameof(options), "The chunk size must be a multiple of 320 KiB below 60 MiB.");
        if (_options.MaxAttempts < 1 || _options.MaxSessionRestarts < 0)
            throw new ArgumentOutOfRangeException(nameof(options));
        if (!StorageKey.IsValidSegment(_options.Collection))
            throw new ArgumentException("The collection name is not a valid storage segment.", nameof(options));
        if (_options.GraphBaseAddress.Scheme != Uri.UriSchemeHttps)
            throw new ArgumentException("Microsoft Graph must be reached over HTTPS.", nameof(options));
    }

    /// <summary>
    /// An HTTP client suitable for this provider. Redirects are not followed automatically, so the provider can fetch
    /// preauthenticated download URLs without the Graph bearer token.
    /// </summary>
    public static HttpClient CreateHttpClient() => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        AutomaticDecompression = DecompressionMethods.None
    })
    {
        Timeout = TimeSpan.FromMinutes(5)
    };

    /// <summary>Resolves (creating on first use) the app folder of the signed-in account.</summary>
    public async Task<OneDriveAppFolder> ResolveAppFolderAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await RootAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (StorageUnavailableException exception) when (exception.InnerException is OneDriveException inner)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(inner);
            throw;
        }
    }

    public Task<IReadOnlyList<StorageEntry>> ListAsync(StorageKey? folder, CancellationToken cancellationToken) =>
        Guard(async () =>
        {
            await AnchorAsync(cancellationToken).ConfigureAwait(false);
            List<StorageEntry> entries = [];
            Uri? next = ItemUri(folder?.Segments ?? [], $"/children?$select={ItemSelect}&$top=200");
            for (bool first = true; next is not null; first = false)
            {
                Uri pageUri = next;
                using HttpResponseMessage response = await SendAsync(() => new(HttpMethod.Get, pageUri), authenticate: true,
                    HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
                // A missing folder is empty only once the pinned app folder and collection are confirmed intact. A
                // folder disappearing mid-listing fails instead, so a partial listing is never reported as complete.
                if (response.StatusCode == HttpStatusCode.NotFound && first)
                {
                    await ConfirmAnchorsAsync(cancellationToken).ConfigureAwait(false);
                    return (IReadOnlyList<StorageEntry>)[];
                }
                await EnsureSuccessAsync(response, "list a synchronization folder", cancellationToken).ConfigureAwait(false);
                JsonObject page = await ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
                if (page["value"] is not JsonArray values)
                    throw Protocol("A folder listing has no value array.");
                foreach (JsonNode? value in values)
                {
                    if (value is not JsonObject item || item["name"]?.GetValue<string>() is not { } name
                        || !StorageKey.IsValidSegment(name))
                        continue;
                    if (item["folder"] is JsonObject)
                        entries.Add(new(name, true, null));
                    else if (item["file"] is JsonObject && item["size"] is JsonValue size && size.TryGetValue(out long length)
                        && length >= 0)
                        entries.Add(new(name, false, length));
                }
                next = page["@odata.nextLink"]?.GetValue<string>() is { } link ? GraphLink(link) : null;
            }
            return entries;
        });

    public Task<Stream?> OpenReadAsync(StorageKey key, CancellationToken cancellationToken) =>
        Guard(async () =>
        {
            ArgumentNullException.ThrowIfNull(key);
            await AnchorAsync(cancellationToken).ConfigureAwait(false);
            Uri uri = ItemUri(key.Segments, "/content");
            HttpResponseMessage response = await SendAsync(() => new(HttpMethod.Get, uri), authenticate: true,
                HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            try
            {
                if (IsRedirect(response.StatusCode))
                {
                    Uri location = DownloadLocation(response);
                    response.Dispose();
                    // Preauthenticated URL: the Graph bearer token is never sent to it.
                    response = await SendAsync(() => new(HttpMethod.Get, location), authenticate: false,
                        HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                    if (IsRedirect(response.StatusCode))
                        throw Protocol("A download redirected more than once.");
                }
                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    response.Dispose();
                    await ConfirmAnchorsAsync(cancellationToken).ConfigureAwait(false);
                    return null;
                }
                await EnsureSuccessAsync(response, "download a synchronization object", cancellationToken).ConfigureAwait(false);
                Stream content = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                return (Stream?)new ResponseStream(response, content);
            }
            catch
            {
                response.Dispose();
                throw;
            }
        });

    public Task<PublishOutcome> PublishIfAbsentAsync(StorageKey key, Stream content, CancellationToken cancellationToken) =>
        Guard(async () =>
        {
            ArgumentNullException.ThrowIfNull(key);
            ArgumentNullException.ThrowIfNull(content);
            if (!content.CanRead)
                throw new ArgumentException("The content stream is not readable.", nameof(content));
            await AnchorAsync(cancellationToken).ConfigureAwait(false);
            (Stream source, long start, long length, Stream? staged) =
                await PrepareSourceAsync(content, cancellationToken).ConfigureAwait(false);
            await using (staged)
            {
                if (length == 0)
                    throw new NotSupportedException("OneDrive upload sessions cannot publish an empty object.");
                await VerifyCollectionAsync(cancellationToken).ConfigureAwait(false);
                await EnsureFoldersAsync(key.Segments.Take(key.Segments.Count - 1).ToArray(), cancellationToken)
                    .ConfigureAwait(false);
                for (int session = 0; session <= _options.MaxSessionRestarts; session++)
                {
                    Uri? uploadUrl = await CreateUploadSessionAsync(key, cancellationToken).ConfigureAwait(false);
                    if (uploadUrl is null)
                        return PublishOutcome.AlreadyExists;
                    UploadResult result = await UploadAsync(uploadUrl, key, source, start, length, cancellationToken)
                        .ConfigureAwait(false);
                    switch (result)
                    {
                        case UploadResult.Created:
                            return PublishOutcome.Created;
                        case UploadResult.Conflict:
                            if (await ExistsAsync(key, cancellationToken).ConfigureAwait(false))
                                return PublishOutcome.AlreadyExists;
                            throw new OneDriveException(OneDriveFailure.Protocol,
                                $"Publishing '{key}' reported a name conflict, but no object exists under that name.");
                        case UploadResult.SessionLost:
                            // The final fragment may have committed although its response was lost: the existing
                            // object is reported so the caller verifies its content; it is never overwritten.
                            if (await ExistsAsync(key, cancellationToken).ConfigureAwait(false))
                                return PublishOutcome.AlreadyExists;
                            break;
                        case UploadResult.Stalled:
                            break;
                    }
                }
                throw new OneDriveException(OneDriveFailure.UploadSessionInvalid,
                    $"The upload session for '{key}' expired or became invalid repeatedly; retry later.");
            }
        });

    // ---- Root and folders -----------------------------------------------------------------------------------

    private async Task<OneDriveAppFolder> RootAsync(CancellationToken cancellationToken)
    {
        if (_root is not null)
            return _root;
        await _rootLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_root is not null)
                return _root;
            Uri uri = new(_options.GraphBaseAddress, "me/drive/special/approot?$select=id,name,parentReference,specialFolder,folder");
            using HttpResponseMessage response = await SendAsync(() => new(HttpMethod.Get, uri), authenticate: true,
                HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.NotFound)
                throw new OneDriveException(OneDriveFailure.RootUnavailable, "The OneDrive app folder is unavailable.");
            await EnsureSuccessAsync(response, "open the OneDrive app folder", cancellationToken).ConfigureAwait(false);
            JsonObject item = await ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
            string? id = item["id"]?.GetValue<string>();
            string? drive = (item["parentReference"] as JsonObject)?["driveId"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(drive) || item["folder"] is not JsonObject)
                throw Protocol("The app folder response has no item, drive or folder identity.");
            if ((_options.ExpectedDriveId is { } expectedDrive && !string.Equals(expectedDrive, drive, StringComparison.OrdinalIgnoreCase))
                || (_options.ExpectedAppFolderId is { } expectedRoot && !string.Equals(expectedRoot, id, StringComparison.OrdinalIgnoreCase)))
                throw new OneDriveException(OneDriveFailure.RootUnavailable,
                    "The signed-in OneDrive app folder differs from the connected one. Sign out and sign in again to " +
                    "change the synchronization location deliberately.");
            return _root = new(drive, id);
        }
        finally
        {
            _rootLock.Release();
        }
    }

    /// <summary>Resolves the app folder and, once per provider lifetime, pins the collection if it exists.</summary>
    private async Task AnchorAsync(CancellationToken cancellationToken)
    {
        await RootAsync(cancellationToken).ConfigureAwait(false);
        if (_anchored)
            return;
        await _rootLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_anchored)
            {
                await CollectionAsync(cancellationToken).ConfigureAwait(false);
                _anchored = true;
            }
        }
        finally
        {
            _rootLock.Release();
        }
    }

    /// <summary>
    /// Confirms after a 404 that only a child is absent: the pinned app folder still exists and the collection, once
    /// pinned, is still the same folder. Otherwise the storage location is unavailable, never empty.
    /// </summary>
    private Task ConfirmAnchorsAsync(CancellationToken cancellationToken) => CollectionAsync(cancellationToken);

    /// <summary>
    /// The collection folder ID addressed by path inside the pinned app folder, or null when it does not exist (yet).
    /// A pinned collection that disappears or is replaced makes the location unavailable.
    /// </summary>
    private async Task<string?> CollectionAsync(CancellationToken cancellationToken)
    {
        // Deliberately by name: this is the identity check that detects a removed or replaced collection.
        Uri uri = RootItemUri($":/{Uri.EscapeDataString(_options.Collection)}:?$select={ItemSelect},parentReference");
        using HttpResponseMessage response = await SendAsync(() => new(HttpMethod.Get, uri), authenticate: true,
            HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            // Path resolution below a deleted app folder also answers 404, so the folder itself is checked by ID.
            await VerifyRootAsync(cancellationToken).ConfigureAwait(false);
            if (_collectionId is not null)
                throw CollectionUnavailable();
            return null;
        }
        await EnsureSuccessAsync(response, "open the synchronization folder", cancellationToken).ConfigureAwait(false);
        JsonObject item = await ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
        return Pin(item);
    }

    private string Pin(JsonObject item)
    {
        string? id = Text(item["id"]);
        if (string.IsNullOrWhiteSpace(id))
            throw Protocol("The synchronization folder response has no item identity.");
        if (item["folder"] is not JsonObject)
            throw new InvalidDataException("The synchronization folder name in the OneDrive app folder is occupied by a file.");
        string? parent = Text((item["parentReference"] as JsonObject)?["id"]);
        if (parent is not null && !string.Equals(parent, _root!.AppFolderId, StringComparison.OrdinalIgnoreCase))
            throw CollectionUnavailable();
        lock (_knownFolders)
        {
            if (_collectionId is not null && !string.Equals(_collectionId, id, StringComparison.Ordinal))
                throw CollectionUnavailable();
            _collectionId = id;
            _knownFolders.Add("");
        }
        return id;
    }

    /// <summary>
    /// Before any write, checks the pinned collection by ID: it must still be a folder directly inside the pinned app
    /// folder. Requests addressed by the pinned ID can never reach a replacement, and this check also stops writes
    /// into the original collection after it was moved elsewhere in the drive.
    /// </summary>
    private async Task VerifyCollectionAsync(CancellationToken cancellationToken)
    {
        string? collection;
        lock (_knownFolders)
            collection = _collectionId;
        if (collection is null)
            return;
        OneDriveAppFolder root = _root!;
        Uri uri = new(_options.GraphBaseAddress,
            $"drives/{Uri.EscapeDataString(root.DriveId)}/items/{Uri.EscapeDataString(collection)}?$select=id,name,folder,deleted,parentReference");
        using HttpResponseMessage response = await SendAsync(() => new(HttpMethod.Get, uri), authenticate: true,
            HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            await VerifyRootAsync(cancellationToken).ConfigureAwait(false);
            throw CollectionUnavailable();
        }
        await EnsureSuccessAsync(response, "verify the synchronization folder", cancellationToken).ConfigureAwait(false);
        JsonObject item = await ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(Text(item["id"]), collection, StringComparison.Ordinal) || item["folder"] is not JsonObject
            || item["deleted"] is not null
            || !string.Equals(Text(item["name"]), _options.Collection, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(Text((item["parentReference"] as JsonObject)?["id"]), root.AppFolderId, StringComparison.OrdinalIgnoreCase))
            throw CollectionUnavailable();
    }

    /// <summary>Checks the pinned app folder by ID; a removed, replaced or deleted folder is unavailable.</summary>
    private async Task VerifyRootAsync(CancellationToken cancellationToken)
    {
        OneDriveAppFolder root = _root!;
        Uri uri = new(_options.GraphBaseAddress,
            $"drives/{Uri.EscapeDataString(root.DriveId)}/items/{Uri.EscapeDataString(root.AppFolderId)}?$select=id,folder,deleted");
        using HttpResponseMessage response = await SendAsync(() => new(HttpMethod.Get, uri), authenticate: true,
            HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
            throw RootRemoved();
        await EnsureSuccessAsync(response, "verify the OneDrive app folder", cancellationToken).ConfigureAwait(false);
        JsonObject item = await ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(Text(item["id"]), root.AppFolderId, StringComparison.OrdinalIgnoreCase)
            || item["folder"] is not JsonObject || item["deleted"] is not null)
            throw RootRemoved();
    }

    private static OneDriveException RootRemoved() => new(OneDriveFailure.RootUnavailable,
        "The OneDrive app folder was removed or replaced. Nothing was read or written; restore it or sign out and " +
        "sign in again to choose the synchronization location deliberately.");

    private OneDriveException CollectionUnavailable() => new(OneDriveFailure.RootUnavailable,
        $"The '{_options.Collection}' synchronization folder in the OneDrive app folder was removed, moved or replaced " +
        "during synchronization. Nothing further was read or written; synchronize again to re-check the location.");

    private async Task EnsureFoldersAsync(IReadOnlyList<string> segments, CancellationToken cancellationToken)
    {
        // The collection folder itself, then each key folder; creation fails on conflict and an existing folder is
        // accepted, so concurrent initialization by several devices converges on one folder per name. A collection
        // pinned earlier is never recreated.
        for (int depth = -1; depth < segments.Count; depth++)
        {
            string[] path = depth < 0 ? [] : [.. segments.Take(depth + 1)];
            string id = string.Join('/', path);
            lock (_knownFolders)
            {
                if (_knownFolders.Contains(id))
                    continue;
            }
            await CreateFolderAsync(path, cancellationToken).ConfigureAwait(false);
            lock (_knownFolders)
                _knownFolders.Add(id);
        }
    }

    private async Task CreateFolderAsync(string[] path, CancellationToken cancellationToken)
    {
        if (path.Length == 0 && _collectionId is not null)
            throw CollectionUnavailable();
        Uri parent = path.Length == 0 ? RootItemUri("/children") : ItemUri(path[..^1], "/children");
        string name = path.Length == 0 ? _options.Collection : path[^1];
        string body = new JsonObject
        {
            ["name"] = name,
            ["folder"] = new JsonObject(),
            ["@microsoft.graph.conflictBehavior"] = "fail"
        }.ToJsonString();
        using HttpResponseMessage response = await SendAsync(() => new(HttpMethod.Post, parent)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        }, authenticate: true, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.Created or HttpStatusCode.OK)
        {
            if (path.Length == 0)
            {
                JsonObject created = await ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
                created["parentReference"] ??= new JsonObject { ["id"] = _root!.AppFolderId };
                Pin(created);
            }
            return;
        }
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            // The parent vanished: the app folder or collection check reports a lost location; otherwise a key folder
            // was removed concurrently and is recreated by a later attempt.
            await ConfirmAnchorsAsync(cancellationToken).ConfigureAwait(false);
            ForgetKeyFolders();
            throw new OneDriveException(OneDriveFailure.RootUnavailable,
                "A synchronization folder disappeared while it was being prepared; synchronize again.");
        }
        if (response.StatusCode == HttpStatusCode.Conflict)
        {
            if (path.Length == 0)
            {
                if (await CollectionAsync(cancellationToken).ConfigureAwait(false) is not null)
                    return;
                throw new OneDriveException(OneDriveFailure.Protocol,
                    "Creating the synchronization folder reported a conflict, but no folder exists under that name.");
            }
            JsonObject? existing = await GetItemAsync(path, cancellationToken).ConfigureAwait(false);
            if (existing?["folder"] is JsonObject)
                return;
            if (existing is not null)
                throw new InvalidDataException("A synchronization storage folder name is occupied by a file.");
            throw new OneDriveException(OneDriveFailure.Protocol,
                "Creating a synchronization folder reported a conflict, but no folder exists under that name.");
        }
        await EnsureSuccessAsync(response, "create a synchronization folder", cancellationToken).ConfigureAwait(false);
    }

    private void ForgetKeyFolders()
    {
        lock (_knownFolders)
            _knownFolders.RemoveWhere(folder => folder.Length > 0);
    }

    private async Task<JsonObject?> GetItemAsync(IReadOnlyList<string> path, CancellationToken cancellationToken)
    {
        // Graph has interpreted a nested metadata path under "streams" as driveItemStream. Listing the parent
        // avoids that ambiguous lookup and still verifies the actual child and its type after a conflict.
        Uri? next = ItemUri(path.Take(path.Count - 1).ToArray(), $"/children?$select={ItemSelect}&$top=200");
        for (bool first = true; next is not null; first = false)
        {
            Uri pageUri = next;
            using HttpResponseMessage response = await SendAsync(() => new(HttpMethod.Get, pageUri), authenticate: true,
                HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound && first)
            {
                await ConfirmAnchorsAsync(cancellationToken).ConfigureAwait(false);
                return null;
            }
            await EnsureSuccessAsync(response, "read synchronization object metadata", cancellationToken).ConfigureAwait(false);
            JsonObject page = await ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
            if (page["value"] is not JsonArray values)
                throw Protocol("A folder listing has no value array.");
            foreach (JsonNode? value in values)
                if (value is JsonObject item && string.Equals(Text(item["name"]), path[^1], StringComparison.OrdinalIgnoreCase))
                    return item;
            next = page["@odata.nextLink"]?.GetValue<string>() is { } link ? GraphLink(link) : null;
        }
        return null;
    }

    private async Task<bool> ExistsAsync(StorageKey key, CancellationToken cancellationToken)
    {
        JsonObject? item = await GetItemAsync(key.Segments, cancellationToken).ConfigureAwait(false);
        if (item is null)
            return false;
        if (item["file"] is not JsonObject)
            throw new InvalidDataException($"Storage object '{key}' is occupied by a folder or unsupported item.");
        return true;
    }

    // ---- Upload -----------------------------------------------------------------------------------------------

    private enum UploadResult
    {
        Created,
        Conflict,
        SessionLost,

        /// <summary>The session repeatedly reported no progress; a fresh session is started.</summary>
        Stalled
    }

    private async Task<(Stream Source, long Start, long Length, Stream? Staged)> PrepareSourceAsync(Stream content,
        CancellationToken cancellationToken)
    {
        if (content.CanSeek)
            return (content, content.Position, content.Length - content.Position, null);
        // A non-seekable stream cannot be re-read for resumed fragments or restarted sessions, so it is staged once
        // into a private, self-deleting file.
        string directory = _options.StagingDirectory ?? Path.GetTempPath();
        OneDriveTokenCache.CreatePrivateDirectory(directory);
        FileStreamOptions options = new()
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None,
            Options = FileOptions.Asynchronous | FileOptions.DeleteOnClose,
            BufferSize = 81920
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        FileStream staged = new(Path.Combine(directory, $".onedrive-upload-{Guid.NewGuid():N}.tmp"), options);
        try
        {
            await content.CopyToAsync(staged, 81920, cancellationToken).ConfigureAwait(false);
            await staged.FlushAsync(cancellationToken).ConfigureAwait(false);
            return (staged, 0, staged.Length, staged);
        }
        catch
        {
            await staged.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// The upload-session request body. The ID-relative URL already names the new file; <c>name</c> repeats it as the
    /// API reference requires, and <c>conflictBehavior=fail</c> makes the service enforce create-if-absent. The
    /// documented optional <c>fileSize</c> is deliberately absent: live OneDrive Personal answers 400
    /// <c>invalidRequest</c> when it is present, so quota exhaustion is detected during the upload instead.
    /// </summary>
    internal static JsonObject UploadSessionBody(string name) => new()
    {
        ["item"] = new JsonObject
        {
            ["@microsoft.graph.conflictBehavior"] = "fail",
            ["name"] = name
        }
    };

    /// <summary>Creates an upload session that fails on an existing name; null means the object already exists.</summary>
    private async Task<Uri?> CreateUploadSessionAsync(StorageKey key, CancellationToken cancellationToken)
    {
        Uri uri = ItemUri(key.Segments, "/createUploadSession");
        string body = UploadSessionBody(key.Name).ToJsonString();
        using HttpResponseMessage response = await SendAsync(() =>
        {
            HttpRequestMessage request = new(HttpMethod.Post, uri)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
            // The body holds only the protocol file name and the conflict behaviour, never content.
            request.Options.Set(RequestDescription, body);
            return request;
        }, authenticate: true, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            await ConfirmAnchorsAsync(cancellationToken).ConfigureAwait(false);
            ForgetKeyFolders();
            throw new OneDriveException(OneDriveFailure.RootUnavailable,
                $"The folder of '{key}' disappeared before publication; synchronize again.");
        }
        if (response.StatusCode == HttpStatusCode.Conflict)
        {
            if (await ExistsAsync(key, cancellationToken).ConfigureAwait(false))
                return null;
            throw new OneDriveException(OneDriveFailure.Protocol,
                $"Creating an upload session for '{key}' reported a conflict, but no object exists under that name.");
        }
        await EnsureSuccessAsync(response, "create an upload session", cancellationToken).ConfigureAwait(false);
        JsonObject session = await ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
        if (session["uploadUrl"]?.GetValue<string>() is not { } url || !Uri.TryCreate(url, UriKind.Absolute, out Uri? upload)
            || upload.Scheme != Uri.UriSchemeHttps)
            throw Protocol("The upload session has no HTTPS upload URL.");
        return upload;
    }

    /// <summary>
    /// Uploads the prepared bytes through one session. Server-reported offsets are validated against the payload
    /// length; a response that does not move past the highest confirmed offset counts against a per-session stall
    /// budget that never resets, so retransmitting a reported missing range is allowed but cannot loop indefinitely.
    /// </summary>
    private async Task<UploadResult> UploadAsync(Uri uploadUrl, StorageKey key, Stream source, long start, long length,
        CancellationToken cancellationToken)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent((int)Math.Min(_options.ChunkSize, length));
        bool created = false;
        try
        {
            long offset = 0;
            long confirmed = 0;
            int failures = 0;
            int stalls = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int count = (int)Math.Min(_options.ChunkSize, length - offset);
                source.Position = start + offset;
                await source.ReadExactlyAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                HttpResponseMessage? response = null;
                try
                {
                    using HttpRequestMessage request = new(HttpMethod.Put, uploadUrl)
                    {
                        Content = new ByteArrayContent(buffer, 0, count)
                    };
                    request.Content.Headers.ContentRange = new ContentRangeHeaderValue(offset, offset + count - 1, length);
                    // The upload URL is preauthenticated; Graph rejects (and must never receive) a bearer token there.
                    response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken)
                        .ConfigureAwait(false);
                    response.RequestMessage ??= request;
                }
                catch (Exception exception) when (IsTransport(exception, cancellationToken))
                {
                    // The fragment, including a final one that may have committed, has an unknown outcome.
                    if (++failures >= _options.MaxAttempts)
                        throw new OneDriveException(OneDriveFailure.Network, $"Uploading '{key}' failed repeatedly.", exception);
                    await _options.Delay(Backoff(failures), cancellationToken).ConfigureAwait(false);
                    long? resume = await QueryNextOffsetAsync(uploadUrl, length, cancellationToken).ConfigureAwait(false);
                    if (resume is null)
                        return UploadResult.SessionLost;
                    offset = resume.Value;
                    continue;
                }
                using (response)
                {
                    switch (response.StatusCode)
                    {
                        case HttpStatusCode.Accepted:
                            {
                                JsonObject status = await ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
                                // Progress is never assumed: without reported ranges the session state is queried.
                                long? next = NextExpected(status, length)
                                    ?? await QueryNextOffsetAsync(uploadUrl, length, cancellationToken).ConfigureAwait(false);
                                if (next is null)
                                    return UploadResult.SessionLost;
                                if (next.Value > confirmed)
                                {
                                    confirmed = next.Value;
                                    failures = 0;
                                }
                                else if (++stalls >= _options.MaxAttempts)
                                    return UploadResult.Stalled;
                                offset = next.Value;
                                continue;
                            }
                        case HttpStatusCode.OK or HttpStatusCode.Created:
                            {
                                JsonObject item = await ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
                                created = true;
                                if (!string.Equals(Text(item["name"]), key.Name, StringComparison.Ordinal)
                                    || item["size"] is not JsonValue size || !size.TryGetValue(out long committed)
                                    || committed != length)
                                    throw Protocol($"The uploaded object does not match the requested name and length of '{key}'.");
                                return UploadResult.Created;
                            }
                        case HttpStatusCode.Conflict:
                            // Another publisher committed the same name first; this session's bytes are discarded.
                            return UploadResult.Conflict;
                        case HttpStatusCode.Forbidden:
                            {
                                // Without an up-front size, a full drive is reported while fragments are uploaded.
                                OneDriveException failure = await FailureAsync(response, "upload a fragment", cancellationToken)
                                    .ConfigureAwait(false);
                                if (failure.Failure == OneDriveFailure.QuotaExceeded)
                                    throw failure;
                                return UploadResult.SessionLost;
                            }
                        case HttpStatusCode.NotFound or HttpStatusCode.Gone or HttpStatusCode.Unauthorized:
                            return UploadResult.SessionLost;
                        case HttpStatusCode.RequestedRangeNotSatisfiable:
                            {
                                if (++failures >= _options.MaxAttempts)
                                    throw new OneDriveException(OneDriveFailure.UploadSessionInvalid,
                                        $"The upload session for '{key}' repeatedly rejected its byte ranges.");
                                long? resume = await QueryNextOffsetAsync(uploadUrl, length, cancellationToken).ConfigureAwait(false);
                                if (resume is null)
                                    return UploadResult.SessionLost;
                                offset = resume.Value;
                                continue;
                            }
                        case HttpStatusCode.InsufficientStorage:
                            throw await FailureAsync(response, "upload a fragment", cancellationToken).ConfigureAwait(false);
                        default:
                            if (IsRetryable(response.StatusCode))
                            {
                                if (++failures >= _options.MaxAttempts)
                                    throw await FailureAsync(response, "upload a fragment", cancellationToken).ConfigureAwait(false);
                                await WaitToRetryAsync(response, failures, cancellationToken).ConfigureAwait(false);
                                long? resume = await QueryNextOffsetAsync(uploadUrl, length, cancellationToken).ConfigureAwait(false);
                                if (resume is null)
                                    return UploadResult.SessionLost;
                                offset = resume.Value;
                                continue;
                            }
                            throw await FailureAsync(response, "upload a fragment", cancellationToken).ConfigureAwait(false);
                    }
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            // Discards any uncommitted bytes; a committed or expired session simply no longer exists.
            if (!created)
                await CancelSessionAsync(uploadUrl).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The first missing byte, or null when the session no longer exists or expects nothing further (expired or
    /// possibly committed); the caller then checks for the object before starting a fresh session.
    /// </summary>
    private async Task<long?> QueryNextOffsetAsync(Uri uploadUrl, long length, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await SendAsync(() => new(HttpMethod.Get, uploadUrl), authenticate: false,
            HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
            return null;
        await EnsureSuccessAsync(response, "query an upload session", cancellationToken).ConfigureAwait(false);
        return NextExpected(await ReadJsonAsync(response, cancellationToken).ConfigureAwait(false), length);
    }

    /// <summary>
    /// The lowest start of the reported <c>nextExpectedRanges</c> (<c>start-</c> or <c>start-end</c>), or null when none
    /// are reported. Malformed ranges or ranges outside the declared payload are protocol errors.
    /// </summary>
    internal static long? NextExpected(JsonObject status, long length)
    {
        JsonNode? node = status["nextExpectedRanges"];
        if (node is null)
            return null;
        if (node is not JsonArray ranges)
            throw Protocol("The upload session reported malformed byte ranges.");
        long? first = null;
        foreach (JsonNode? range in ranges)
        {
            if (range is not JsonValue value || !value.TryGetValue(out string? text))
                throw Protocol("The upload session reported a malformed byte range.");
            int dash = text.IndexOf('-', StringComparison.Ordinal);
            if (dash <= 0 || !TryParseOffset(text.AsSpan(0, dash), out long begin))
                throw Protocol("The upload session reported a malformed byte range.");
            ReadOnlySpan<char> rest = text.AsSpan(dash + 1);
            long end = length - 1;
            if (!rest.IsEmpty && !TryParseOffset(rest, out end))
                throw Protocol("The upload session reported a malformed byte range.");
            if (begin >= length || end < begin || end >= length)
                throw Protocol("The upload session reported a byte range outside the uploaded object.");
            first = first is null ? begin : Math.Min(first.Value, begin);
        }
        return first;

        static bool TryParseOffset(ReadOnlySpan<char> text, out long value) =>
            long.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out value);
    }

    private async Task CancelSessionAsync(Uri uploadUrl)
    {
        // Best effort: uncommitted sessions also expire on their own and never become visible objects.
        try
        {
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
            using HttpResponseMessage _ = await _http.SendAsync(new HttpRequestMessage(HttpMethod.Delete, uploadUrl),
                timeout.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or IOException)
        {
        }
    }

    // ---- HTTP -------------------------------------------------------------------------------------------------

    private Uri RootItemUri(string suffix)
    {
        OneDriveAppFolder root = _root ?? throw new InvalidOperationException("The app folder has not been resolved.");
        return new(_options.GraphBaseAddress,
            $"drives/{Uri.EscapeDataString(root.DriveId)}/items/{Uri.EscapeDataString(root.AppFolderId)}{suffix}");
    }

    /// <summary>
    /// Address of a collection object. Once the collection is pinned, it is addressed by its item ID, so a replacement
    /// folder with the same name and matching child paths is never reached. Before that (the collection does not exist
    /// yet), objects are addressed by path inside the pinned app folder; never through the mutable approot alias.
    /// </summary>
    private Uri ItemUri(IReadOnlyList<string> segments, string suffix)
    {
        OneDriveAppFolder root = _root ?? throw new InvalidOperationException("The app folder has not been resolved.");
        string? collection;
        lock (_knownFolders)
            collection = _collectionId;
        StringBuilder path = new($"drives/{Uri.EscapeDataString(root.DriveId)}/items/");
        if (collection is not null)
        {
            path.Append(Uri.EscapeDataString(collection));
            if (segments.Count == 0)
                return new(_options.GraphBaseAddress, path.Append(suffix).ToString());
            path.Append(":/");
        }
        else
            path.Append(Uri.EscapeDataString(root.AppFolderId)).Append(":/").Append(Uri.EscapeDataString(_options.Collection));
        for (int index = 0; index < segments.Count; index++)
        {
            // Keys are validated on construction; this defends the URL against any future relaxation.
            if (!StorageKey.IsValidSegment(segments[index]))
                throw new ArgumentException("A storage key segment contains unsupported characters.", nameof(segments));
            if (collection is null || index > 0)
                path.Append('/');
            path.Append(Uri.EscapeDataString(segments[index]));
        }
        path.Append(':').Append(suffix);
        return new(_options.GraphBaseAddress, path.ToString());
    }

    private Uri GraphLink(string link)
    {
        if (!Uri.TryCreate(link, UriKind.Absolute, out Uri? uri) || uri.Scheme != Uri.UriSchemeHttps
            || !string.Equals(uri.Host, _options.GraphBaseAddress.Host, StringComparison.OrdinalIgnoreCase)
            || !uri.AbsolutePath.StartsWith(_options.GraphBaseAddress.AbsolutePath, StringComparison.Ordinal))
            throw Protocol("A listing continuation link does not point to Microsoft Graph.");
        return uri;
    }

    private static Uri DownloadLocation(HttpResponseMessage response)
    {
        Uri? location = response.Headers.Location;
        if (location is null || !location.IsAbsoluteUri || location.Scheme != Uri.UriSchemeHttps)
            throw Protocol("A download redirect has no absolute HTTPS location.");
        return location;
    }

    private static bool IsRedirect(HttpStatusCode status) =>
        status is HttpStatusCode.Found or HttpStatusCode.Moved or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;

    private static bool IsRetryable(HttpStatusCode status) =>
        status is HttpStatusCode.TooManyRequests or HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway
            or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;

    /// <summary>
    /// Statuses meaning the service understood and refused this request; repeating the same request cannot succeed.
    /// </summary>
    private static bool IsRejected(HttpStatusCode status) =>
        status is HttpStatusCode.BadRequest or HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotAcceptable
            or HttpStatusCode.LengthRequired or HttpStatusCode.RequestEntityTooLarge or HttpStatusCode.RequestUriTooLong
            or HttpStatusCode.UnsupportedMediaType or HttpStatusCode.UnprocessableEntity;

    private static bool IsTransport(Exception exception, CancellationToken cancellationToken) =>
        exception is HttpRequestException or IOException
        || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested);

    /// <summary>
    /// Sends one logical request with the provider's single bounded retry policy (throttling, 5xx, network) and one
    /// forced token refresh after 401. The request factory builds a fresh message per attempt.
    /// </summary>
    private async Task<HttpResponseMessage> SendAsync(Func<HttpRequestMessage> create, bool authenticate,
        HttpCompletionOption completion, CancellationToken cancellationToken)
    {
        bool refreshed = false;
        // One correlation ID per logical request, as Microsoft recommends, echoed by Graph for support investigations.
        string clientRequestId = Guid.NewGuid().ToString("D");
        for (int attempt = 1; ; attempt++)
        {
            using HttpRequestMessage request = create();
            if (authenticate)
            {
                string token = await _tokens.GetAccessTokenAsync(refreshed, cancellationToken).ConfigureAwait(false);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                request.Headers.TryAddWithoutValidation("client-request-id", clientRequestId);
                request.Headers.TryAddWithoutValidation("return-client-request-id", "true");
            }
            HttpResponseMessage response;
            try
            {
                response = await _http.SendAsync(request, completion, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (IsTransport(exception, cancellationToken))
            {
                Report(request, null);
                if (attempt >= _options.MaxAttempts)
                    throw new OneDriveException(OneDriveFailure.Network, "Microsoft Graph could not be reached.", exception);
                await _options.Delay(Backoff(attempt), cancellationToken).ConfigureAwait(false);
                continue;
            }
            // Method, URL and the diagnostic description remain readable after the request is disposed.
            response.RequestMessage ??= request;
            Report(request, response);
            if (authenticate && response.StatusCode == HttpStatusCode.Unauthorized && !refreshed)
            {
                response.Dispose();
                refreshed = true;
                attempt--;
                continue;
            }
            if (IsRetryable(response.StatusCode) && attempt < _options.MaxAttempts)
            {
                using (response)
                    await WaitToRetryAsync(response, attempt, cancellationToken).ConfigureAwait(false);
                continue;
            }
            return response;
        }
    }

    /// <summary>
    /// Waits as the response asks before a retry. A requested delay beyond <see cref="OneDriveStorageOptions.MaxRetryDelay"/>
    /// is never shortened: the operation fails as throttled without waiting or retrying.
    /// </summary>
    private async Task WaitToRetryAsync(HttpResponseMessage response, int attempt, CancellationToken cancellationToken)
    {
        TimeSpan delay = RetryDelay(response, attempt);
        if (delay > _options.MaxRetryDelay)
            throw new OneDriveException(OneDriveFailure.Throttled,
                $"Microsoft Graph asked to retry after {delay.TotalSeconds:0} s; synchronization will retry later.")
            { RetryAfter = delay };
        await _options.Delay(delay, cancellationToken).ConfigureAwait(false);
    }

    private TimeSpan RetryDelay(HttpResponseMessage response, int attempt) => RequestedDelay(response) ?? Backoff(attempt);

    /// <summary>The delay the response's Retry-After header requires, if any.</summary>
    private TimeSpan? RequestedDelay(HttpResponseMessage response)
    {
        RetryConditionHeaderValue? retryAfter = response.Headers.RetryAfter;
        TimeSpan? requested = retryAfter?.Delta
            ?? (retryAfter?.Date is { } date ? date - _options.TimeProvider.GetUtcNow() : null);
        return requested is { } value && value < TimeSpan.Zero ? TimeSpan.Zero : requested;
    }

    private TimeSpan Backoff(int attempt)
    {
        double seconds = Math.Min(Math.Pow(2, attempt - 1), _options.MaxRetryDelay.TotalSeconds);
        return TimeSpan.FromSeconds(seconds * (0.75 + Random.Shared.NextDouble() * 0.5));
    }

    private async Task EnsureSuccessAsync(HttpResponseMessage response, string operation, CancellationToken cancellationToken)
    {
        if (!response.IsSuccessStatusCode)
            throw await FailureAsync(response, operation, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Header-level diagnostics for each exchange; preauthenticated URLs are reduced to their host.</summary>
    private void Report(HttpRequestMessage request, HttpResponseMessage? response)
    {
        if (_options.Diagnostics is null || request.RequestUri is null)
            return;
        request.Options.TryGetValue(RequestDescription, out string? description);
        _options.Diagnostics(OneDriveRequestDiagnostics.FromHeaders(request, _options.GraphBaseAddress, response,
            _options.AccessMode, request: description));
    }

    private async Task<OneDriveException> FailureAsync(HttpResponseMessage response, string operation,
        CancellationToken cancellationToken)
    {
        byte[] body = await ReadErrorAsync(response, cancellationToken).ConfigureAwait(false);
        HttpRequestMessage? request = response.RequestMessage;
        string? description = null;
        request?.Options.TryGetValue(RequestDescription, out description);
        OneDriveRequestDiagnostics diagnostics = OneDriveRequestDiagnostics.FromHeaders(request, _options.GraphBaseAddress,
            response, _options.AccessMode, operation, description).WithError(body);
        _options.Diagnostics?.Invoke(diagnostics);
        string? outer = diagnostics.ErrorCode, inner = diagnostics.InnerErrorCode;
        string? code = inner ?? outer;
        int status = (int)response.StatusCode;
        string detail = string.Join(", ", new[] { $"HTTP {status}", outer, inner }.Where(part => part is not null).Distinct());
        OneDriveFailure failure = response.StatusCode switch
        {
            HttpStatusCode.Unauthorized => OneDriveFailure.AuthenticationRequired,
            HttpStatusCode.Forbidden when "quotaLimitReached" == outer || "quotaLimitReached" == inner => OneDriveFailure.QuotaExceeded,
            HttpStatusCode.Forbidden => OneDriveFailure.PermissionDenied,
            HttpStatusCode.InsufficientStorage => OneDriveFailure.QuotaExceeded,
            HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable => OneDriveFailure.Throttled,
            _ when status >= 500 => OneDriveFailure.Server,
            _ when IsRejected(response.StatusCode) => OneDriveFailure.RequestRejected,
            _ => OneDriveFailure.Protocol
        };
        string message = failure switch
        {
            OneDriveFailure.AuthenticationRequired =>
                $"OneDrive rejected the credentials ({detail}). Run 'artisanlogbook sync onedrive login' to sign in again.",
            OneDriveFailure.PermissionDenied =>
                $"OneDrive denied access while trying to {operation} ({detail}). Check the consent granted to the " +
                "application; see the troubleshooting section of docs/companion/onedrive.md before changing the " +
                "authorization mode.",
            OneDriveFailure.QuotaExceeded => $"The OneDrive storage quota is exhausted ({detail}); free space and retry.",
            OneDriveFailure.Throttled => $"Microsoft Graph throttled the request to {operation} ({detail}); retry later.",
            OneDriveFailure.Server => $"Microsoft Graph failed to {operation} ({detail}); retry later.",
            OneDriveFailure.RequestRejected =>
                $"Microsoft Graph rejected the request to {operation} ({detail}); repeating it will not help.",
            _ => $"Microsoft Graph could not {operation} ({detail})."
        };
        if (diagnostics.RequestId is { } requestId)
            message += $" Microsoft request-id: {requestId}.";
        if (failure is OneDriveFailure.Protocol or OneDriveFailure.RequestRejected or OneDriveFailure.PermissionDenied)
            message += " Run 'artisanlogbook sync onedrive run --diagnostics' for sanitized request details.";
        return new(failure, message)
        {
            ErrorCode = code,
            Diagnostics = diagnostics,
            // Every retryable status keeps its requested delay, including a final 502/504 whose retries are exhausted.
            RetryAfter = IsRetryable(response.StatusCode) ? RequestedDelay(response) : null
        };
    }

    /// <summary>Reads the bounded error body; it is parsed only for sanitized diagnostics, never logged verbatim.</summary>
    private static async Task<byte[]> ReadErrorAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            return await ReadBoundedAsync(response, MaximumErrorBytes, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException
            or HttpRequestException or OneDriveException)
        {
            return [];
        }
    }

    private static async Task<JsonObject> ReadJsonAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        byte[] body = await ReadBoundedAsync(response, 4 * 1024 * 1024, cancellationToken).ConfigureAwait(false);
        try
        {
            return JsonNode.Parse(body) as JsonObject ?? throw Protocol("Microsoft Graph returned an unexpected response.");
        }
        catch (JsonException exception)
        {
            throw new OneDriveException(OneDriveFailure.Protocol, "Microsoft Graph returned malformed JSON.", exception);
        }
    }

    private static async Task<byte[]> ReadBoundedAsync(HttpResponseMessage response, int limit, CancellationToken cancellationToken)
    {
        await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using MemoryStream buffer = new();
        byte[] chunk = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > limit)
                throw Protocol("A Microsoft Graph response exceeded its size limit.");
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    private static OneDriveException Protocol(string message) => new(OneDriveFailure.Protocol, message);

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue(out string? text) ? text : null;

    private static async Task<T> Guard<T>(Func<Task<T>> operation)
    {
        try
        {
            return await operation().ConfigureAwait(false);
        }
        catch (OneDriveException exception)
        {
            throw new StorageUnavailableException(exception.Message, exception)
            {
                Kind = KindOf(exception.Failure),
                RetryAfter = exception.RetryAfter
            };
        }
        catch (Exception exception) when (exception is HttpRequestException
            or (IOException and not StorageUnavailableException))
        {
            throw new StorageUnavailableException($"OneDrive transfer failed ({exception.GetType().Name}).",
                new OneDriveException(OneDriveFailure.Network, "The OneDrive transfer was interrupted.", exception))
            {
                Kind = StorageFailureKind.Network
            };
        }
    }

    /// <summary>Maps a OneDrive failure to the provider-neutral classification synchronization acts on.</summary>
    public static StorageFailureKind KindOf(OneDriveFailure failure) => failure switch
    {
        OneDriveFailure.AuthenticationRequired or OneDriveFailure.AuthenticationFailed
            or OneDriveFailure.SecureStorageUnavailable => StorageFailureKind.AuthenticationRequired,
        OneDriveFailure.PermissionDenied => StorageFailureKind.PermissionDenied,
        OneDriveFailure.RootUnavailable => StorageFailureKind.RootUnavailable,
        OneDriveFailure.Throttled => StorageFailureKind.Throttled,
        OneDriveFailure.Network => StorageFailureKind.Network,
        OneDriveFailure.Server or OneDriveFailure.UploadSessionInvalid => StorageFailureKind.Server,
        OneDriveFailure.QuotaExceeded => StorageFailureKind.QuotaExceeded,
        OneDriveFailure.RequestRejected => StorageFailureKind.Rejected,
        _ => StorageFailureKind.Unavailable
    };

    /// <summary>Content stream that owns, and disposes, its HTTP response.</summary>
    private sealed class ResponseStream(HttpResponseMessage response, Stream inner) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override int Read(Span<byte> buffer) => inner.Read(buffer);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            inner.ReadAsync(buffer, offset, count, cancellationToken);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            inner.ReadAsync(buffer, cancellationToken);
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
                response.Dispose();
            }
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync().ConfigureAwait(false);
            response.Dispose();
            await base.DisposeAsync().ConfigureAwait(false);
        }
    }
}
