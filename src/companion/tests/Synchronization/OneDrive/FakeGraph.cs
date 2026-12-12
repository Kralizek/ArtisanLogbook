using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

using ArtisanLogbook.RemoteStorage.OneDrive;

namespace Tests.OneDrive;

/// <summary>
/// Deterministic in-memory emulation of the Microsoft Graph v1.0 OneDrive operations used by the provider, following
/// the documented personal-account semantics: the approot alias (creating the app folder when missing), item-ID and
/// ID-relative path addressing (<c>/drives/{d}/items/{id}:/path:</c>), paginated children, create-only folders and
/// upload sessions (conflictBehavior=fail, 320 KiB fragments, nextExpectedRanges, commit on the last byte, 409 at
/// commit when the name was taken meanwhile), preauthenticated upload and download hosts, and 507 for quota.
/// </summary>
internal sealed class FakeGraph : HttpMessageHandler
{
    public const string GraphHost = "graph.microsoft.com";
    public const string UploadHost = "upload.example.test";
    public const string DownloadHost = "download.example.test";
    public const string SecretMarker = "sig-SECRET";

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Item> _items = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Session> _sessions = new(StringComparer.Ordinal);
    private int _ids;
    private long _downloaded;

    public FakeGraph()
    {
        _items[""] = new("approot-1", null);
    }

    public Uri BaseAddress { get; } = new($"https://{GraphHost}/v1.0/");

    public string DriveId { get; set; } = "drive-1";

    public string AppRootId => _items[""].Id;

    public string IdOf(string path)
    {
        lock (_gate)
            return _items[path].Id;
    }

    public IReadOnlyDictionary<string, string> Snapshot(string prefix)
    {
        lock (_gate)
            return _items.Where(entry => entry.Key == prefix || entry.Key.StartsWith(prefix + "/", StringComparison.Ordinal))
                .ToDictionary(entry => entry.Key, entry => entry.Value.Id + ":" + Convert.ToHexString(entry.Value.Content ?? []));
    }

    public HashSet<string> AcceptedTokens { get; } = new(StringComparer.Ordinal) { "token-1" };

    /// <summary>Additionally accepts tokens issued elsewhere, such as by <see cref="FakeIdentity"/>.</summary>
    public Func<string, bool>? AcceptToken { get; set; }

    public int PageSize { get; set; } = 3;

    public long QuotaRemaining { get; set; } = long.MaxValue;

    public HttpStatusCode? RootStatus { get; set; }

    /// <summary>Runs before any emulation; a non-null response (or an exception) replaces the normal handling.</summary>
    public Func<HttpRequestMessage, HttpResponseMessage?>? Intercept { get; set; }

    /// <summary>Serves the /me/drive comparison requests of the upload diagnostics instead of flagging them.</summary>
    public bool AllowDiagnosticAliases { get; set; }

    /// <summary>Called inside the commit of an upload session before the name check (e.g. to let a rival win).</summary>
    public Action<string>? BeforeCommit { get; set; }

    /// <summary>Commits the next completed upload and then loses its response, like a dropped connection.</summary>
    public bool LoseNextCommitResponse { get; set; }

    public List<RecordedRequest> Requests { get; } = [];

    public List<string> Violations { get; } = [];

    public int CommittedUploads { get; private set; }

    /// <summary>Bytes handed out by download streams so far; lets tests prove downloads are not pre-buffered.</summary>
    public long DownloadedBytes => Interlocked.Read(ref _downloaded);

    public int OpenSessions
    {
        get { lock (_gate) return _sessions.Count; }
    }

    /// <summary>Retry delays requested by providers created through <see cref="Storage"/> (never actually waited).</summary>
    public List<TimeSpan> Delays { get; } = [];

    public OneDriveStorage Storage(IOneDriveAccessTokenSource? tokens = null, OneDriveStorageOptions? options = null) =>
        new(new HttpClient(this, disposeHandler: false), tokens ?? new StaticTokens(), (options ?? new()) with
        {
            GraphBaseAddress = BaseAddress,
            Delay = (delay, cancellationToken) =>
            {
                lock (_gate)
                    Delays.Add(delay);
                return cancellationToken.IsCancellationRequested ? Task.FromCanceled(cancellationToken) : Task.CompletedTask;
            },
            StagingDirectory = options?.StagingDirectory ?? Path.Combine(Path.GetTempPath(), "ArtisanLogbook.OneDrive.Tests")
        });

    // ---- State inspection and manipulation ---------------------------------------------------------------------

    public byte[]? File(string path)
    {
        lock (_gate)
            return _items.TryGetValue(path, out Item? item) ? item.Content : null;
    }

    public bool Exists(string path)
    {
        lock (_gate)
            return _items.ContainsKey(path);
    }

    public IReadOnlyList<string> Paths()
    {
        lock (_gate)
            return [.. _items.Keys.Where(path => path.Length > 0).Order(StringComparer.Ordinal)];
    }

    public void PutFile(string path, byte[] content)
    {
        lock (_gate)
            _items[path] = new(NewId(), content);
    }

    public void PutFolder(string path)
    {
        lock (_gate)
            _items[path] = new(NewId(), null);
    }

    public void Delete(string path)
    {
        lock (_gate)
            foreach (string key in _items.Keys.Where(key => key == path || key.StartsWith(path + "/", StringComparison.Ordinal)).ToArray())
                _items.Remove(key);
    }

    /// <summary>Deletes the app folder and its contents; the next alias request creates a new, empty one.</summary>
    public void DeleteAppFolder()
    {
        lock (_gate)
            _items.Clear();
    }

    /// <summary>
    /// Replaces the app folder behind the alias: the old folder and its contents stay addressable by ID (as if moved
    /// elsewhere in the drive) while the alias now resolves to a new, empty folder.
    /// </summary>
    public string ReplaceAppFolder()
    {
        lock (_gate)
        {
            string detached = $"~detached-{++_ids}";
            foreach ((string path, Item item) in _items.ToArray())
            {
                _items.Remove(path);
                _items[path.Length == 0 ? detached : $"{detached}/{path}"] = item;
            }
            _items[""] = new(NewId(), null);
            return detached;
        }
    }

    /// <summary>
    /// Replaces a top-level folder of the app folder with a new folder of the same name holding copies of every child
    /// at the same paths, but with new item IDs. The original is either moved elsewhere in the drive (still
    /// addressable by ID, no longer a child of the app folder) or deleted.
    /// </summary>
    public void ReplaceCollection(string name = "sync", bool keepOriginal = true)
    {
        lock (_gate)
        {
            string moved = $"~moved-{++_ids}";
            if (keepOriginal)
                _items[moved] = new(NewId(), null);
            foreach ((string path, Item item) in _items.Where(entry => entry.Key == name
                    || entry.Key.StartsWith(name + "/", StringComparison.Ordinal)).ToArray())
            {
                _items.Remove(path);
                if (keepOriginal)
                    _items[$"{moved}/{path}"] = item;
                _items[path] = new(NewId(), item.Content is null ? null : (byte[])item.Content.Clone());
            }
        }
    }

    public void ExpireSessions()
    {
        lock (_gate)
            _sessions.Clear();
    }

    public static HttpResponseMessage Error(HttpStatusCode status, string code, TimeSpan? retryAfter = null,
        string? innerCode = null)
    {
        JsonObject error = new() { ["code"] = code, ["message"] = $"Simulated {code}." };
        if (innerCode is not null)
            error["innerError"] = new JsonObject { ["code"] = innerCode };
        HttpResponseMessage response = Json(status, new JsonObject { ["error"] = error });
        if (retryAfter is { } delay)
            response.Headers.RetryAfter = new RetryConditionHeaderValue(delay);
        return response;
    }

    // ---- Emulation -------------------------------------------------------------------------------------------

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Uri uri = request.RequestUri!;
        bool authorized = request.Headers.Authorization is not null;
        byte[] body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
        lock (_gate)
            Requests.Add(new(request.Method, uri, authorized));
        if (uri.Scheme != Uri.UriSchemeHttps)
            Violation($"Non-HTTPS request to {uri.Host}.");
        if (uri.Host != GraphHost && authorized)
            Violation($"A bearer token was sent to {uri.Host}.");

        if (Intercept?.Invoke(request) is { } intercepted)
            return intercepted;

        return uri.Host switch
        {
            GraphHost => HandleGraph(request, uri, body),
            UploadHost => HandleUpload(request, uri, body),
            DownloadHost => HandleDownload(uri),
            _ => new HttpResponseMessage(HttpStatusCode.BadGateway)
        };
    }

    private HttpResponseMessage HandleGraph(HttpRequestMessage request, Uri uri, byte[] body)
    {
        if (request.Headers.Authorization is not { Scheme: "Bearer", Parameter: { } token }
            || !(AcceptedTokens.Contains(token) || AcceptToken?.Invoke(token) == true))
            return Error(HttpStatusCode.Unauthorized, "InvalidAuthenticationToken");
        string path = Uri.UnescapeDataString(uri.AbsolutePath)[BaseAddress.AbsolutePath.Length..];
        Dictionary<string, string> query = Query(uri);
        lock (_gate)
        {
            if (request.Method == HttpMethod.Get && path.Contains(":/streams/", StringComparison.Ordinal)
                && path.EndsWith(':') && query.ContainsKey("$select"))
                return Json(HttpStatusCode.BadRequest, new JsonObject
                {
                    ["error"] = new JsonObject
                    {
                        ["code"] = "BadRequest",
                        ["message"] = "Parsing OData Select and Expand failed: Could not find a property named 'file' on type 'microsoft.graph.driveItemStream'."
                    }
                });
            if (path.StartsWith("me/drive/special/approot", StringComparison.Ordinal) && RootStatus is { } rootStatus)
                return Error(rootStatus, rootStatus == HttpStatusCode.Forbidden ? "accessDenied" : "itemNotFound");
            if (path == "me/drive/special/approot" && request.Method == HttpMethod.Get)
            {
                // Graph creates the app folder on first use, including after it was deleted.
                if (!_items.ContainsKey(""))
                    _items[""] = new(NewId(), null);
                return Json(HttpStatusCode.OK, Describe("", _items[""], root: true));
            }
            if (AllowDiagnosticAliases && path == "me/drive" && request.Method == HttpMethod.Get)
                return Json(HttpStatusCode.OK, new JsonObject { ["id"] = DriveId, ["driveType"] = "personal" });
            if (AllowDiagnosticAliases && path.StartsWith("me/drive/items/", StringComparison.Ordinal))
                path = $"drives/{DriveId}/items/{path["me/drive/items/".Length..]}";
            else if (AllowDiagnosticAliases && path.StartsWith("me/drive/special/approot:/", StringComparison.Ordinal))
                path = $"drives/{DriveId}/items/{_items[""].Id}:/{path["me/drive/special/approot:/".Length..]}";
            else if (path.StartsWith("me/", StringComparison.Ordinal))
            {
                Violation($"An object was addressed through a mutable alias: {path}.");
                return Error(HttpStatusCode.BadRequest, "invalidRequest");
            }

            // drives/{drive-id}/items/{item-id}[/children|/content|/createUploadSession|:/relative/path:{suffix}]
            const string Drives = "drives/";
            int items = path.IndexOf("/items/", StringComparison.Ordinal);
            if (!path.StartsWith(Drives, StringComparison.Ordinal) || items < 0)
                return Error(HttpStatusCode.BadRequest, "invalidRequest");
            string drive = path[Drives.Length..items];
            string rest = path[(items + "/items/".Length)..];
            int end = rest.IndexOfAny([':', '/']);
            string id = end < 0 ? rest : rest[..end];
            string tail = end < 0 ? "" : rest[end..];
            if (drive != DriveId || ResolveId(id) is not { } basePath)
                return Error(HttpStatusCode.NotFound, "itemNotFound");
            string item = basePath;
            string suffix = tail;
            if (tail.StartsWith(":/", StringComparison.Ordinal))
            {
                int close = tail.IndexOf(':', 2);
                if (close < 0)
                    return Error(HttpStatusCode.BadRequest, "invalidRequest");
                string relative = tail[2..close];
                item = basePath.Length == 0 ? relative : $"{basePath}/{relative}";
                suffix = tail[(close + 1)..];
            }
            return (suffix, request.Method.Method) switch
            {
                ("", "GET") => _items.TryGetValue(item, out Item? found)
                    ? Json(HttpStatusCode.OK, Describe(item, found, root: item.Length == 0))
                    : Error(HttpStatusCode.NotFound, "itemNotFound"),
                ("/children", "GET") => List(item, query),
                ("/children", "POST") => CreateFolder(item, body),
                ("/content", "GET") => _items.TryGetValue(item, out Item? file) && file.Content is not null
                    ? Redirect(file)
                    : Error(HttpStatusCode.NotFound, "itemNotFound"),
                ("/createUploadSession", "POST") => CreateSession(item, body),
                ("", "DELETE") => DeleteItem(item),
                _ => Error(HttpStatusCode.BadRequest, "invalidRequest")
            };
        }
    }

    private string? ResolveId(string id)
    {
        foreach ((string path, Item item) in _items)
            if (item.Id == id)
                return path;
        return null;
    }

    private HttpResponseMessage List(string folder, Dictionary<string, string> query)
    {
        if (!_items.TryGetValue(folder, out Item? item) || item.Content is not null)
            return Error(HttpStatusCode.NotFound, "itemNotFound");
        string prefix = folder.Length == 0 ? "" : folder + "/";
        string[] children = [.. _items.Keys
            .Where(key => key.Length > prefix.Length && key.StartsWith(prefix, StringComparison.Ordinal)
                && !key[prefix.Length..].Contains('/') && !(folder.Length == 0 && key.StartsWith('~')))
            .Order(StringComparer.Ordinal)];
        int skip = query.TryGetValue("$skiptoken", out string? token) ? int.Parse(token) : 0;
        JsonArray value = [.. children.Skip(skip).Take(PageSize).Select(child => (JsonNode)Describe(child, _items[child]))];
        JsonObject page = new() { ["value"] = value };
        if (skip + PageSize < children.Length)
            page["@odata.nextLink"] = new Uri(BaseAddress,
                $"drives/{DriveId}/items/{item.Id}/children?$top={PageSize}&$skiptoken={skip + PageSize}").AbsoluteUri;
        return Json(HttpStatusCode.OK, page);
    }

    private HttpResponseMessage CreateFolder(string parent, byte[] body)
    {
        JsonObject request = JsonNode.Parse(body)!.AsObject();
        string name = request["name"]!.GetValue<string>();
        if (request["@microsoft.graph.conflictBehavior"]?.GetValue<string>() != "fail")
            Violation("A folder was created without conflictBehavior=fail.");
        if (!_items.TryGetValue(parent, out Item? container) || container.Content is not null)
            return Error(HttpStatusCode.NotFound, "itemNotFound");
        string path = parent.Length == 0 ? name : $"{parent}/{name}";
        if (_items.ContainsKey(path))
            return Error(HttpStatusCode.Conflict, "nameAlreadyExists");
        Item folder = new(NewId(), null);
        _items[path] = folder;
        return Json(HttpStatusCode.Created, Describe(path, folder));
    }

    private HttpResponseMessage DeleteItem(string path)
    {
        if (path.Length == 0 || !_items.ContainsKey(path))
            return Error(HttpStatusCode.NotFound, "itemNotFound");
        foreach (string key in _items.Keys.Where(key => key == path || key.StartsWith(path + "/", StringComparison.Ordinal)).ToArray())
            _items.Remove(key);
        return new HttpResponseMessage(HttpStatusCode.NoContent);
    }

    private HttpResponseMessage CreateSession(string path, byte[] body)
    {
        // Graph documents the body as optional; conflictBehavior then defaults to fail.
        JsonObject item = (body.Length == 0 ? null : JsonNode.Parse(body)?["item"] as JsonObject) ?? [];
        if (item["@microsoft.graph.conflictBehavior"]?.GetValue<string>() is not (null or "fail"))
            Violation("An upload session was created without conflictBehavior=fail.");
        if (item["name"] is { } name && name.GetValue<string>() != path[(path.LastIndexOf('/') + 1)..])
            Violation("The upload session name differs from its path.");
        // Live OneDrive Personal rejects the documented optional fileSize property.
        if (item.ContainsKey("fileSize"))
            return Error(HttpStatusCode.BadRequest, "invalidRequest");
        string parent = path[..Math.Max(0, path.LastIndexOf('/'))];
        if (!_items.TryGetValue(parent, out Item? container) || container.Content is not null)
            return Error(HttpStatusCode.NotFound, "itemNotFound");
        if (_items.ContainsKey(path))
            return Error(HttpStatusCode.Conflict, "nameAlreadyExists");
        string id = $"s{++_ids}";
        _sessions[id] = new(path);
        return Json(HttpStatusCode.OK, new JsonObject
        {
            ["uploadUrl"] = $"https://{UploadHost}/session/{id}?{SecretMarker}",
            ["expirationDateTime"] = DateTimeOffset.UtcNow.AddDays(1).ToString("O")
        });
    }

    private HttpResponseMessage HandleUpload(HttpRequestMessage request, Uri uri, byte[] body)
    {
        string id = uri.AbsolutePath["/session/".Length..];
        lock (_gate)
        {
            if (!_sessions.TryGetValue(id, out Session? session))
                return Error(HttpStatusCode.NotFound, "itemNotFound");
            if (request.Method == HttpMethod.Delete)
            {
                _sessions.Remove(id);
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            if (request.Method == HttpMethod.Get)
                return Json(HttpStatusCode.OK, Status(session));
            if (request.Method != HttpMethod.Put)
                return Error(HttpStatusCode.MethodNotAllowed, "invalidRequest");

            ContentRangeHeaderValue? range = request.Content?.Headers.ContentRange;
            // The session learns the object size from the first fragment's Content-Range total.
            if (range is not { From: { } from, To: { } to, Length: { } total } || to - from + 1 != body.Length
                || to >= total || (session.Content is not null && session.Content.LongLength != total))
                return Error(HttpStatusCode.BadRequest, "invalidRange");
            if (body.Length > 60 * 1024 * 1024 || (to + 1 < total && body.Length % (320 * 1024) != 0))
                Violation($"Fragment of {body.Length} bytes is not a 320 KiB multiple below 60 MiB.");
            if (from != session.Next)
                return Error(HttpStatusCode.RequestedRangeNotSatisfiable, "invalidRange");
            if (total > QuotaRemaining)
                return Error(HttpStatusCode.InsufficientStorage, "quotaLimitReached");
            session.Content ??= new byte[total];
            body.CopyTo(session.Content, from);
            session.Next = to + 1;
            if (session.Next < total)
                return Json(HttpStatusCode.Accepted, Status(session));

            BeforeCommit?.Invoke(session.Path);
            if (total > QuotaRemaining)
                return Error(HttpStatusCode.InsufficientStorage, "quotaLimitReached");
            // Committing an existing name fails; the session survives so the client could choose a new name.
            if (_items.ContainsKey(session.Path))
                return Error(HttpStatusCode.Conflict, "nameAlreadyExists");
            Item file = new(NewId(), session.Content!);
            _items[session.Path] = file;
            _sessions.Remove(id);
            QuotaRemaining -= total;
            CommittedUploads++;
            if (LoseNextCommitResponse)
            {
                LoseNextCommitResponse = false;
                throw new HttpRequestException("Simulated lost response after commit.");
            }
            return Json(HttpStatusCode.Created, Describe(session.Path, file));
        }
    }

    private HttpResponseMessage HandleDownload(Uri uri)
    {
        string id = uri.AbsolutePath.TrimStart('/');
        lock (_gate)
        {
            Item? item = _items.Values.FirstOrDefault(candidate => candidate.Id == id && candidate.Content is not null);
            if (item is null)
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new TrackingStream(item.Content!, this))
            };
        }
    }

    private HttpResponseMessage Redirect(Item file)
    {
        HttpResponseMessage response = new(HttpStatusCode.Found);
        response.Headers.Location = new Uri($"https://{DownloadHost}/{file.Id}?{SecretMarker}");
        return response;
    }

    private JsonObject Describe(string path, Item item, bool root = false)
    {
        JsonObject parent = new() { ["driveId"] = DriveId, ["driveType"] = "personal" };
        if (!root && _items.TryGetValue(path[..Math.Max(0, path.LastIndexOf('/'))], out Item? container))
            parent["id"] = container.Id;
        JsonObject result = new()
        {
            ["id"] = item.Id,
            ["name"] = root ? "Artisan Logbook" : path[(path.LastIndexOf('/') + 1)..],
            ["parentReference"] = parent
        };
        if (item.Content is null)
            result["folder"] = new JsonObject { ["childCount"] = 0 };
        else
        {
            result["file"] = new JsonObject { ["mimeType"] = "application/octet-stream" };
            result["size"] = item.Content.LongLength;
        }
        if (root)
            result["specialFolder"] = new JsonObject { ["name"] = "approot" };
        return result;
    }

    private static JsonObject Status(Session session) => new()
    {
        ["nextExpectedRanges"] = new JsonArray($"{session.Next}-")
    };

    private static HttpResponseMessage Json(HttpStatusCode status, JsonObject body) => new(status)
    {
        Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
    };

    private static Dictionary<string, string> Query(Uri uri) =>
        uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Split('=', 2))
            .ToDictionary(part => Uri.UnescapeDataString(part[0]), part => part.Length > 1 ? Uri.UnescapeDataString(part[1]) : "");

    private string NewId() => $"item-{++_ids}";

    private void Violation(string message)
    {
        lock (_gate)
            Violations.Add(message);
    }

    internal sealed record RecordedRequest(HttpMethod Method, Uri Uri, bool Authorized);

    private sealed record Item(string Id, byte[]? Content);

    private sealed class Session(string path)
    {
        public string Path { get; } = path;
        public byte[]? Content { get; set; }
        public long Next { get; set; }
    }

    private sealed class TrackingStream(byte[] content, FakeGraph owner) : MemoryStream(content, writable: false)
    {
        public override int Read(byte[] buffer, int offset, int count)
        {
            int read = base.Read(buffer, offset, count);
            Interlocked.Add(ref owner._downloaded, read);
            return read;
        }

        public override int Read(Span<byte> buffer)
        {
            byte[] copy = new byte[buffer.Length];
            int read = Read(copy, 0, copy.Length);
            copy.AsSpan(0, read).CopyTo(buffer);
            return read;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Read(buffer.Span));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Task.FromResult(Read(buffer, offset, count));
    }
}

/// <summary>A token source that records how it was used.</summary>
internal sealed class StaticTokens(string token = "token-1") : IOneDriveAccessTokenSource
{
    public string Token { get; set; } = token;

    public string? RefreshedToken { get; set; }

    public int Calls { get; private set; }

    public int ForcedRefreshes { get; private set; }

    public Exception? Failure { get; set; }

    public Task<string> GetAccessTokenAsync(bool forceRefresh, CancellationToken cancellationToken)
    {
        Calls++;
        if (Failure is not null)
            throw Failure;
        if (forceRefresh)
        {
            ForcedRefreshes++;
            if (RefreshedToken is not null)
                Token = RefreshedToken;
        }
        return Task.FromResult(Token);
    }
}
