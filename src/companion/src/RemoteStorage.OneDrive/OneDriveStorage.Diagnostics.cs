using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace ArtisanLogbook.RemoteStorage.OneDrive;

public enum OneDriveDiagnosticsOutcome
{
    Passed,
    Failed,
    Skipped,
    /// <summary>A historical compatibility probe was rejected as the live service is known to do; not a failure.</summary>
    ExpectedFailure
}

/// <summary>One probe step: what was tried, its outcome and the sanitized exchange that decided it.</summary>
public sealed record OneDriveDiagnosticsStep(string Name, string Description, OneDriveDiagnosticsOutcome Outcome,
    string Detail, OneDriveRequestDiagnostics? Request = null);

/// <summary>Result of <see cref="OneDriveStorage.RunUploadDiagnosticsAsync"/>.</summary>
public sealed record OneDriveUploadDiagnosticsReport(string Folder, OneDriveAccessMode? AccessMode,
    IReadOnlyList<OneDriveDiagnosticsStep> Steps, bool FolderRemoved);

public sealed partial class OneDriveStorage
{
    /// <summary>Prefix required for the isolated diagnostic collection; the probe refuses any other collection.</summary>
    public const string DiagnosticsCollectionPrefix = "diagnostics-";

    private const string ProbeFileName = "probe.txt";
    private const int ProbeLength = 64;

    /// <summary>A fresh, unique name for an isolated diagnostic collection inside the app folder.</summary>
    public static string NewDiagnosticsCollection(DateTimeOffset now) =>
        $"{DiagnosticsCollectionPrefix}{now.UtcDateTime:yyyyMMdd'T'HHmmss'Z'}-{Guid.NewGuid():N}"[..(DiagnosticsCollectionPrefix.Length + 25)];

    /// <summary>
    /// Compares upload-session request variants inside a new, isolated diagnostic collection of the app folder. It
    /// never touches another collection: the configured collection must carry <see cref="DiagnosticsCollectionPrefix"/>
    /// and must not exist yet. Variant sessions are cancelled immediately, so they write no bytes; only the final
    /// end-to-end check publishes a small probe object through the production path. The folder is then deleted by its
    /// ID unless <paramref name="keep"/> is set.
    /// </summary>
    public async Task<OneDriveUploadDiagnosticsReport> RunUploadDiagnosticsAsync(bool keep, CancellationToken cancellationToken)
    {
        if (!_options.Collection.StartsWith(DiagnosticsCollectionPrefix, StringComparison.Ordinal))
            throw new InvalidOperationException("Upload diagnostics run only in an isolated diagnostics collection.");
        List<OneDriveDiagnosticsStep> steps = [];
        OneDriveAppFolder root;
        try
        {
            root = await RootAsync(cancellationToken).ConfigureAwait(false);
            steps.Add(new("app-folder", "Resolve the app folder through /me/drive/special/approot",
                OneDriveDiagnosticsOutcome.Passed,
                $"drive {root.DriveId} ({Describe(root.DriveId)}); app folder {root.AppFolderId} ({Describe(root.AppFolderId)})"));
        }
        catch (OneDriveException exception)
        {
            steps.Add(Failed("app-folder", "Resolve the app folder through /me/drive/special/approot", exception));
            return new(_options.Collection, _options.AccessMode, steps, false);
        }

        steps.Add(await DriveIdentityAsync(root, cancellationToken).ConfigureAwait(false));

        string? folder;
        try
        {
            if (await CollectionAsync(cancellationToken).ConfigureAwait(false) is not null)
                throw new InvalidOperationException($"The diagnostic folder '{_options.Collection}' already exists.");
            await EnsureFoldersAsync([], cancellationToken).ConfigureAwait(false);
            lock (_knownFolders)
                folder = _collectionId;
            steps.Add(new("create-folder", $"Create the isolated folder '{_options.Collection}' in the app folder (by ID, conflict fail)",
                OneDriveDiagnosticsOutcome.Passed, $"folder {folder} ({Describe(folder!)})"));
        }
        catch (OneDriveException exception)
        {
            steps.Add(Failed("create-folder", $"Create the isolated folder '{_options.Collection}'", exception));
            return new(_options.Collection, _options.AccessMode, steps, false);
        }

        bool removed = false;
        try
        {
            foreach ((string name, string description, string path, string? body, bool historical) in Variants(root, folder!))
            {
                if (name == "unescaped-ids" && path == Variants(root, folder!).First().Path)
                {
                    steps.Add(new(name, description, OneDriveDiagnosticsOutcome.Skipped,
                        "The IDs contain no characters that are escaped, so this equals the production request."));
                    continue;
                }
                OneDriveDiagnosticsStep step = await UploadSessionVariantAsync(name, description,
                    new Uri(_options.GraphBaseAddress, path), body, cancellationToken).ConfigureAwait(false);
                if (historical && step.Outcome == OneDriveDiagnosticsOutcome.Failed && step.Request?.Status == 400)
                    step = step with
                    {
                        Outcome = OneDriveDiagnosticsOutcome.ExpectedFailure,
                        Detail = "Rejected as OneDrive Personal is known to reject fileSize; synchronization no longer sends it. " + step.Detail
                    };
                steps.Add(step);
            }
            steps.Add(await EndToEndAsync(cancellationToken).ConfigureAwait(false));
            steps.Add(await NestedEndToEndAsync(cancellationToken).ConfigureAwait(false));
        }
        finally
        {
            if (!keep)
            {
                OneDriveDiagnosticsStep cleanup = await DeleteFolderAsync(root, folder!, cancellationToken).ConfigureAwait(false);
                removed = cleanup.Outcome == OneDriveDiagnosticsOutcome.Passed;
                steps.Add(cleanup);
            }
        }
        return new(_options.Collection, _options.AccessMode, steps, removed);
    }

    /// <summary>
    /// Upload-session requests to compare. <c>production</c> is exactly what synchronization sends;
    /// <c>legacy-file-size</c> is the historical request that live OneDrive Personal rejected, kept as an explicitly
    /// labelled compatibility probe. The remaining variants only help locate a future incompatibility.
    /// </summary>
    private IEnumerable<(string Name, string Description, string Path, string? Body, bool Historical)> Variants(
        OneDriveAppFolder root, string folder)
    {
        string drive = Uri.EscapeDataString(root.DriveId), id = Uri.EscapeDataString(folder);
        string session = $"drives/{drive}/items/{id}:/{ProbeFileName}:/createUploadSession";
        string production = UploadSessionBody(ProbeFileName).ToJsonString();
        yield return ("production", "Production request: parent ID + file name, body {conflictBehavior, name}",
            session, production, false);
        yield return ("legacy-file-size", "Historical compatibility probe (not used by synchronization): production plus fileSize",
            session, LegacyUploadSessionBody(ProbeFileName, ProbeLength), true);
        yield return ("conflict-only", "As production with only conflictBehavior=fail in the item",
            session, new JsonObject { ["item"] = new JsonObject { ["@microsoft.graph.conflictBehavior"] = "fail" } }.ToJsonString(), false);
        yield return ("empty-body", "As production with an empty JSON body (documented default conflictBehavior is fail)",
            session, "{}", false);
        yield return ("no-body", "As production without any request body", session, null, false);
        yield return ("unescaped-ids", "As production with drive and item IDs not percent-escaped",
            $"drives/{root.DriveId}/items/{folder}:/{ProbeFileName}:/createUploadSession", production, false);
        yield return ("me-drive-items", "Production body through /me/drive/items/{parent-id} (comparison only)",
            $"me/drive/items/{id}:/{ProbeFileName}:/createUploadSession", production, false);
        yield return ("approot-path", "Production body through the /me/drive/special/approot path alias (comparison only)",
            $"me/drive/special/approot:/{Uri.EscapeDataString(_options.Collection)}/{ProbeFileName}:/createUploadSession", production, false);
    }

    /// <summary>The body sent before live acceptance showed that OneDrive Personal rejects <c>fileSize</c>.</summary>
    private static string LegacyUploadSessionBody(string name, long length) => new JsonObject
    {
        ["item"] = new JsonObject
        {
            ["@microsoft.graph.conflictBehavior"] = "fail",
            ["name"] = name,
            ["fileSize"] = length
        }
    }.ToJsonString();

    /// <summary>One createUploadSession request; a created session is cancelled at once, so nothing is written.</summary>
    private async Task<OneDriveDiagnosticsStep> UploadSessionVariantAsync(string name, string description, Uri uri, string? body,
        CancellationToken cancellationToken)
    {
        try
        {
            using HttpResponseMessage response = await SendAsync(() =>
            {
                HttpRequestMessage request = new(HttpMethod.Post, uri);
                if (body is not null)
                    request.Content = new StringContent(body, Encoding.UTF8, "application/json");
                request.Options.Set(RequestDescription, body ?? "(no body)");
                return request;
            }, authenticate: true, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.OK or HttpStatusCode.Created)
            {
                OneDriveRequestDiagnostics request = Diagnose(response);
                JsonObject session = await ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
                if (session["uploadUrl"]?.GetValue<string>() is { } url && Uri.TryCreate(url, UriKind.Absolute, out Uri? upload)
                    && upload.Scheme == Uri.UriSchemeHttps)
                {
                    await CancelSessionAsync(upload).ConfigureAwait(false);
                    return new(name, description, OneDriveDiagnosticsOutcome.Passed,
                        $"Upload session created on {upload.Host} and cancelled; nothing was written.", request);
                }
                return new(name, description, OneDriveDiagnosticsOutcome.Failed, "The response has no HTTPS upload URL.", request);
            }
            OneDriveException failure = await FailureAsync(response, "create an upload session", cancellationToken).ConfigureAwait(false);
            return Failed(name, description, failure);
        }
        catch (OneDriveException exception)
        {
            return Failed(name, description, exception);
        }
    }

    /// <summary>
    /// The production publish path in the diagnostic collection: create, publish again (create-if-absent must report the
    /// existing object without replacing it), then read the object back and compare the bytes.
    /// </summary>
    private async Task<OneDriveDiagnosticsStep> EndToEndAsync(CancellationToken cancellationToken)
    {
        const string description = "Production PublishIfAbsentAsync of probe.json, then again with different bytes " +
            "(Created, then AlreadyExists without replacement), then read back";
        byte[] content = Encoding.UTF8.GetBytes($"{{\"probe\":\"artisan-logbook upload diagnostics\",\"at\":\"{_options.TimeProvider.GetUtcNow():O}\"}}");
        byte[] rival = Encoding.UTF8.GetBytes("{\"probe\":\"must not replace the first object\"}");
        StorageKey key = StorageKey.Of("probe.json");
        try
        {
            PublishOutcome first = await PublishIfAbsentAsync(key, new MemoryStream(content), cancellationToken).ConfigureAwait(false);
            PublishOutcome second = await PublishIfAbsentAsync(key, new MemoryStream(rival), cancellationToken).ConfigureAwait(false);
            byte[]? read = null;
            await using (Stream? stream = await OpenReadAsync(key, cancellationToken).ConfigureAwait(false))
            {
                if (stream is not null)
                {
                    using MemoryStream copy = new();
                    await stream.CopyToAsync(copy, cancellationToken).ConfigureAwait(false);
                    read = copy.ToArray();
                }
            }
            bool passed = first == PublishOutcome.Created && second == PublishOutcome.AlreadyExists
                && read is not null && read.AsSpan().SequenceEqual(content);
            return new("end-to-end", description, passed ? OneDriveDiagnosticsOutcome.Passed : OneDriveDiagnosticsOutcome.Failed,
                $"first {first}, second {second}, read back {(read is null ? "nothing"
                    : read.AsSpan().SequenceEqual(content) ? "the first object's bytes (identical)"
                    : read.AsSpan().SequenceEqual(rival) ? "the second publisher's bytes — overwritten" : "different bytes")}");
        }
        catch (StorageUnavailableException exception)
        {
            return exception.InnerException is OneDriveException inner
                ? Failed("end-to-end", description, inner)
                : new("end-to-end", description, OneDriveDiagnosticsOutcome.Failed, exception.Message);
        }
    }

    private async Task<OneDriveDiagnosticsStep> NestedEndToEndAsync(CancellationToken cancellationToken)
    {
        const string description = "Publish through existing nested stream folders with a fresh provider, then verify immutability";
        StorageKey firstKey = StorageKey.Of("streams", "diagnostic-stream", "first.json");
        StorageKey secondKey = StorageKey.Of("streams", "diagnostic-stream", "second.json");
        byte[] content = Encoding.UTF8.GetBytes("{\"probe\":\"nested publication\"}");
        try
        {
            PublishOutcome first = await PublishIfAbsentAsync(firstKey, new MemoryStream(content), cancellationToken).ConfigureAwait(false);
            OneDriveStorage fresh = new(_http, _tokens, _options);
            PublishOutcome second = await fresh.PublishIfAbsentAsync(secondKey, new MemoryStream(content), cancellationToken).ConfigureAwait(false);
            PublishOutcome conflict = await fresh.PublishIfAbsentAsync(secondKey, new MemoryStream([1]), cancellationToken).ConfigureAwait(false);
            await using Stream? read = await fresh.OpenReadAsync(secondKey, cancellationToken).ConfigureAwait(false);
            using MemoryStream copy = new();
            if (read is not null)
                await read.CopyToAsync(copy, cancellationToken).ConfigureAwait(false);
            bool passed = first == PublishOutcome.Created && second == PublishOutcome.Created
                && conflict == PublishOutcome.AlreadyExists && read is not null && copy.ToArray().AsSpan().SequenceEqual(content);
            return new("nested-end-to-end", description, passed ? OneDriveDiagnosticsOutcome.Passed : OneDriveDiagnosticsOutcome.Failed,
                $"first {first}, fresh provider {second}, conflict {conflict}, original bytes {(passed ? "verified" : "not verified")}");
        }
        catch (StorageUnavailableException exception)
        {
            return exception.InnerException is OneDriveException inner
                ? Failed("nested-end-to-end", description, inner)
                : new("nested-end-to-end", description, OneDriveDiagnosticsOutcome.Failed, exception.Message);
        }
    }

    /// <summary>Reads the drive identity through /me/drive to compare its form with approot's parentReference.</summary>
    private async Task<OneDriveDiagnosticsStep> DriveIdentityAsync(OneDriveAppFolder root, CancellationToken cancellationToken)
    {
        const string description = "Compare /me/drive id with the app folder's parentReference.driveId (read-only)";
        try
        {
            Uri uri = new(_options.GraphBaseAddress, "me/drive?$select=id,driveType");
            using HttpResponseMessage response = await SendAsync(() => new(HttpMethod.Get, uri), authenticate: true,
                HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                OneDriveException failure = await FailureAsync(response, "read the drive", cancellationToken).ConfigureAwait(false);
                return new("drive-id", description, OneDriveDiagnosticsOutcome.Skipped,
                    "Not readable with this authorization (expected with AppFolder); not a failure.", failure.Diagnostics);
            }
            OneDriveRequestDiagnostics request = Diagnose(response);
            JsonObject drive = await ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
            string? id = Text(drive["id"]);
            string type = Text(drive["driveType"]) ?? "unknown";
            string comparison = id is null ? "no id returned"
                : string.Equals(id, root.DriveId, StringComparison.Ordinal) ? "identical"
                : string.Equals(id, root.DriveId, StringComparison.OrdinalIgnoreCase) ? "differs only by case"
                : string.Equals(id.TrimStart('0'), root.DriveId.TrimStart('0'), StringComparison.OrdinalIgnoreCase) ? "differs by leading zeros"
                : "different";
            return new("drive-id", description, OneDriveDiagnosticsOutcome.Passed,
                $"/me/drive {id} ({type}); parentReference {root.DriveId}: {comparison}", request);
        }
        catch (OneDriveException exception)
        {
            return Failed("drive-id", description, exception);
        }
    }

    private async Task<OneDriveDiagnosticsStep> DeleteFolderAsync(OneDriveAppFolder root, string folder, CancellationToken cancellationToken)
    {
        string description = $"Delete the isolated folder '{_options.Collection}' by its ID";
        try
        {
            Uri uri = new(_options.GraphBaseAddress,
                $"drives/{Uri.EscapeDataString(root.DriveId)}/items/{Uri.EscapeDataString(folder)}");
            using HttpResponseMessage response = await SendAsync(() => new(HttpMethod.Delete, uri), authenticate: true,
                HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
                return new("cleanup", description, OneDriveDiagnosticsOutcome.Passed, "Deleted (it stays in the OneDrive recycle bin).",
                    Diagnose(response));
            return Failed("cleanup", description, await FailureAsync(response, "delete the diagnostic folder", cancellationToken)
                .ConfigureAwait(false));
        }
        catch (OneDriveException exception)
        {
            return Failed("cleanup", description, exception);
        }
    }

    private OneDriveRequestDiagnostics Diagnose(HttpResponseMessage response)
    {
        HttpRequestMessage request = response.RequestMessage!;
        request.Options.TryGetValue(RequestDescription, out string? description);
        return OneDriveRequestDiagnostics.FromHeaders(request, _options.GraphBaseAddress, response, _options.AccessMode,
            request: description);
    }

    private static OneDriveDiagnosticsStep Failed(string name, string description, OneDriveException exception) =>
        new(name, description, OneDriveDiagnosticsOutcome.Failed, $"{exception.Failure}: {exception.Message}", exception.Diagnostics);

    private static string Describe(string id) =>
        $"{id.Length} characters{(id.Any(c => !char.IsAsciiLetterOrDigit(c)) ? ", contains " + string.Concat(id.Where(c => !char.IsAsciiLetterOrDigit(c)).Distinct()) : "")}";
}
