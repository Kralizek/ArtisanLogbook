using System.Net;
using System.Text;
using System.Text.Json.Nodes;

using ArtisanLogbook.RemoteStorage;
using ArtisanLogbook.RemoteStorage.OneDrive;

using NUnit.Framework;

namespace Tests.OneDrive;

[TestFixture]
public sealed class OneDriveDiagnosticsTests
{
    private const string RequestId = "11111111-2222-3333-4444-555555555555";
    private FakeGraph _graph = null!;

    [SetUp]
    public void SetUp() => _graph = new FakeGraph();

    [TearDown]
    public void TearDown()
    {
        Assert.That(_graph.Violations, Is.Empty);
        _graph.Dispose();
    }

    private static bool IsUploadSession(HttpRequestMessage request) =>
        request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/createUploadSession", StringComparison.Ordinal);

    private static string Body(HttpRequestMessage request) =>
        request.Content is null ? "" : request.Content.ReadAsStringAsync().GetAwaiter().GetResult();

    /// <summary>The live failure: Graph answers createUploadSession with 400 invalidRequest and support identifiers.</summary>
    private static HttpResponseMessage InvalidRequest(HttpRequestMessage request)
    {
        JsonObject error = new()
        {
            ["code"] = "invalidRequest",
            ["message"] = $"Invalid request at https://upload.example.test/x?{FakeGraph.SecretMarker} for eyJhbGciOi.eyJzdWIi.c2lnbmF0dXJl\n\"quoted\"",
            ["innerError"] = new JsonObject { ["code"] = "invalidParameter", ["request-id"] = RequestId, ["date"] = "2026-12-01T10:00:00" }
        };
        HttpResponseMessage response = new(HttpStatusCode.BadRequest)
        {
            Content = new StringContent(new JsonObject { ["error"] = error }.ToJsonString(), Encoding.UTF8, "application/json")
        };
        response.Headers.TryAddWithoutValidation("request-id", RequestId);
        if (request.Headers.TryGetValues("client-request-id", out IEnumerable<string>? client))
            response.Headers.TryAddWithoutValidation("client-request-id", client.Single());
        return response;
    }

    [Test]
    public void AFailedUploadSessionReportsSanitizedActionableDiagnostics()
    {
        List<OneDriveRequestDiagnostics> observed = [];
        _graph.Intercept = request => IsUploadSession(request) ? InvalidRequest(request) : null;
        OneDriveStorage storage = _graph.Storage(options: new() { AccessMode = OneDriveAccessMode.AppFolder, Diagnostics = observed.Add });

        StorageUnavailableException error = Assert.ThrowsAsync<StorageUnavailableException>(() => storage.PublishIfAbsentAsync(
            StorageKey.Of("artisan-logbook-sync.json"), new MemoryStream([1, 2, 3]), CancellationToken.None))!;
        OneDriveException inner = (OneDriveException)error.InnerException!;
        OneDriveRequestDiagnostics diagnostics = inner.Diagnostics!;

        Assert.Multiple(() =>
        {
            Assert.That(diagnostics.Method, Is.EqualTo("POST"));
            Assert.That(diagnostics.Operation, Is.EqualTo("create an upload session"));
            Assert.That(diagnostics.Endpoint, Is.EqualTo(
                $"/v1.0/drives/drive-1/items/{_graph.IdOf("sync")}:/artisan-logbook-sync.json:/createUploadSession"));
            Assert.That(diagnostics.Status, Is.EqualTo(400));
            Assert.That(diagnostics.ErrorCode, Is.EqualTo("invalidRequest"));
            Assert.That(diagnostics.InnerErrorCode, Is.EqualTo("invalidParameter"));
            Assert.That(diagnostics.RequestId, Is.EqualTo(RequestId));
            Assert.That(Guid.TryParse(diagnostics.ClientRequestId, out _), Is.True);
            Assert.That(diagnostics.AccessMode, Is.EqualTo(OneDriveAccessMode.AppFolder));
            Assert.That(diagnostics.Request, Is.EqualTo(
                "{\"item\":{\"@microsoft.graph.conflictBehavior\":\"fail\",\"name\":\"artisan-logbook-sync.json\"}}"));
            Assert.That(diagnostics.ErrorMessage, Does.StartWith("Invalid request at <url> for <redacted>"));
            Assert.That(inner.Message, Does.Contain("HTTP 400, invalidRequest, invalidParameter")
                .And.Contain($"request-id: {RequestId}").And.Contain("--diagnostics"));
            Assert.That(observed[^1], Is.EqualTo(diagnostics), "The observer receives the detailed failure.");
        });
        foreach (string text in observed.Select(entry => entry.ToString()).Append(inner.Message))
            Assert.That(text, Does.Not.Contain(FakeGraph.SecretMarker).And.Not.Contain("token-1").And.Not.Contain("eyJ")
                .And.Not.Contain("Bearer").And.Not.Contain("\n"));
    }

    [Test]
    public async Task GraphRequestsCarryOneClientRequestIdPerLogicalRequestButUploadUrlsNever()
    {
        List<(string Host, string? ClientRequestId, bool Session)> seen = [];
        bool throttled = false;
        _graph.Intercept = request =>
        {
            request.Headers.TryGetValues("client-request-id", out IEnumerable<string>? values);
            seen.Add((request.RequestUri!.Host, values?.Single(), IsUploadSession(request)));
            if (IsUploadSession(request) && !throttled)
            {
                throttled = true;
                return FakeGraph.Error(HttpStatusCode.ServiceUnavailable, "serviceNotAvailable", TimeSpan.Zero);
            }
            return null;
        };
        List<OneDriveRequestDiagnostics> observed = [];
        OneDriveStorage storage = _graph.Storage(options: new() { Diagnostics = observed.Add });

        Assert.That(await storage.PublishIfAbsentAsync(StorageKey.Of("a.json"), new MemoryStream([1]), CancellationToken.None),
            Is.EqualTo(PublishOutcome.Created));

        Assert.That(seen.Where(request => request.Host == FakeGraph.GraphHost), Has.All.Matches<(string, string? Id, bool)>(
            request => Guid.TryParse(request.Id, out _)));
        Assert.That(seen.Where(request => request.Host != FakeGraph.GraphHost).Select(request => request.ClientRequestId), Has.All.Null);
        Assert.That(seen.Where(request => request.Session).Select(request => request.ClientRequestId).Distinct().Count(), Is.EqualTo(1),
            "A retried request keeps its correlation ID.");
        Assert.That(observed.Select(entry => entry.Endpoint), Has.All.Matches<string>(endpoint =>
            endpoint.StartsWith("/v1.0/", StringComparison.Ordinal) || endpoint == $"<preauthenticated URL on {FakeGraph.UploadHost}>"));
        Assert.That(observed.Select(entry => entry.ToString()), Has.None.Contain(FakeGraph.SecretMarker));
    }

    [Test]
    public void TheProbeRunsOnlyInAnIsolatedDiagnosticsCollection()
    {
        Assert.ThrowsAsync<InvalidOperationException>(() => _graph.Storage().RunUploadDiagnosticsAsync(false, CancellationToken.None));
        Assert.That(_graph.Requests, Is.Empty);
        Assert.That(OneDriveStorage.NewDiagnosticsCollection(DateTimeOffset.UtcNow), Does.StartWith(OneDriveStorage.DiagnosticsCollectionPrefix)
            .And.Matches<string>(StorageKey.IsValidSegment));
    }

    [Test]
    public async Task TheProbeComparesVariantsWithoutTouchingSynchronizationAndCleansUp()
    {
        _graph.AllowDiagnosticAliases = true;
        _graph.DriveId = "D0!1";
        _graph.PutFolder("sync");
        _graph.PutFile("sync/artisan-logbook-sync.json", [7]);
        IReadOnlyDictionary<string, string> sync = _graph.Snapshot("sync");
        string folder = OneDriveStorage.NewDiagnosticsCollection(DateTimeOffset.UtcNow);

        OneDriveUploadDiagnosticsReport report = await _graph.Storage(options: new() { Collection = folder })
            .RunUploadDiagnosticsAsync(keep: false, CancellationToken.None);

        Assert.That(report.Steps.Select(step => (step.Name, step.Outcome)), Is.EqualTo(new[]
        {
            ("app-folder", OneDriveDiagnosticsOutcome.Passed), ("drive-id", OneDriveDiagnosticsOutcome.Passed),
            ("create-folder", OneDriveDiagnosticsOutcome.Passed), ("production", OneDriveDiagnosticsOutcome.Passed),
            ("legacy-file-size", OneDriveDiagnosticsOutcome.ExpectedFailure), ("conflict-only", OneDriveDiagnosticsOutcome.Passed),
            ("empty-body", OneDriveDiagnosticsOutcome.Passed), ("no-body", OneDriveDiagnosticsOutcome.Passed),
            ("unescaped-ids", OneDriveDiagnosticsOutcome.Passed), ("me-drive-items", OneDriveDiagnosticsOutcome.Passed),
            ("approot-path", OneDriveDiagnosticsOutcome.Passed), ("end-to-end", OneDriveDiagnosticsOutcome.Passed),
            ("nested-end-to-end", OneDriveDiagnosticsOutcome.Passed),
            ("cleanup", OneDriveDiagnosticsOutcome.Passed)
        }), () => string.Join('\n', report.Steps));
        Assert.That(report.FolderRemoved, Is.True);
        Assert.That(report.Steps.Single(step => step.Name == "drive-id").Detail, Does.EndWith("identical"));
        Assert.That(_graph.Requests.Any(request => request.Uri.OriginalString.Contains("/drives/D0!1/items/", StringComparison.Ordinal)),
            Is.True, "The unescaped variant really differs from the escaped production request.");
        Assert.That(_graph.Paths(), Is.EquivalentTo(sync.Keys));
        Assert.That(_graph.Snapshot("sync"), Is.EqualTo(sync));
        Assert.That(_graph.OpenSessions, Is.Zero, "Every variant session was cancelled.");
        Assert.That(_graph.CommittedUploads, Is.EqualTo(3), "Only the end-to-end probe objects were written.");
    }

    [Test]
    public async Task TheHistoricalFileSizeProbeIsAnExpectedRejectionAndTheFolderIsKeptOnRequest()
    {
        _graph.AllowDiagnosticAliases = true;
        // The live rejection of fileSize, with support identifiers.
        _graph.Intercept = request => IsUploadSession(request) && Body(request).Contains("fileSize", StringComparison.Ordinal)
            ? InvalidRequest(request) : null;
        string folder = OneDriveStorage.NewDiagnosticsCollection(DateTimeOffset.UtcNow);

        OneDriveUploadDiagnosticsReport report = await _graph.Storage(options: new() { Collection = folder, AccessMode = OneDriveAccessMode.AppFolder })
            .RunUploadDiagnosticsAsync(keep: true, CancellationToken.None);

        Dictionary<string, OneDriveDiagnosticsStep> steps = report.Steps.ToDictionary(step => step.Name);
        Assert.That(steps["production"].Outcome, Is.EqualTo(OneDriveDiagnosticsOutcome.Passed));
        Assert.That(steps["legacy-file-size"].Outcome, Is.EqualTo(OneDriveDiagnosticsOutcome.ExpectedFailure));
        Assert.That(steps["legacy-file-size"].Request!.RequestId, Is.EqualTo(RequestId));
        Assert.That(steps["legacy-file-size"].Request!.InnerErrorCode, Is.EqualTo("invalidParameter"));
        Assert.That(steps["unescaped-ids"].Outcome, Is.EqualTo(OneDriveDiagnosticsOutcome.Skipped), "drive-1 has nothing to escape.");
        Assert.That(steps["end-to-end"].Outcome, Is.EqualTo(OneDriveDiagnosticsOutcome.Passed), steps["end-to-end"].Detail);
        Assert.That(steps["end-to-end"].Detail, Does.Contain("AlreadyExists").And.Contain("identical"));
        Assert.That(steps.ContainsKey("cleanup"), Is.False);
        Assert.That(_graph.Paths(), Is.EquivalentTo(new[] { folder, $"{folder}/probe.json", $"{folder}/streams",
            $"{folder}/streams/diagnostic-stream", $"{folder}/streams/diagnostic-stream/first.json",
            $"{folder}/streams/diagnostic-stream/second.json" }));
        Assert.That(_graph.OpenSessions, Is.Zero);
    }

    [Test]
    public async Task ARejectedProductionRequestIsAFailureNotAnExpectedOne()
    {
        _graph.AllowDiagnosticAliases = true;
        _graph.Intercept = request => IsUploadSession(request) ? InvalidRequest(request) : null;

        OneDriveUploadDiagnosticsReport report = await _graph.Storage(options: new() { Collection = OneDriveStorage.NewDiagnosticsCollection(DateTimeOffset.UtcNow) })
            .RunUploadDiagnosticsAsync(keep: false, CancellationToken.None);

        Dictionary<string, OneDriveDiagnosticsStep> steps = report.Steps.ToDictionary(step => step.Name);
        Assert.That(steps["production"].Outcome, Is.EqualTo(OneDriveDiagnosticsOutcome.Failed));
        Assert.That(steps["end-to-end"].Outcome, Is.EqualTo(OneDriveDiagnosticsOutcome.Failed));
        Assert.That(report.FolderRemoved, Is.True);
    }
}
