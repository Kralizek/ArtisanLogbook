using System.Net;
using System.Net.Http.Headers;

using ArtisanLogbook.RemoteStorage;
using ArtisanLogbook.RemoteStorage.OneDrive;

using NUnit.Framework;

using Tests.Synchronization;

namespace Tests.OneDrive;

[TestFixture]
public sealed class OneDriveStorageTests
{
    private const int Chunk = OneDriveStorageOptions.ChunkAlignment;
    private FakeGraph _graph = null!;

    [SetUp]
    public void SetUp() => _graph = new FakeGraph();

    [TearDown]
    public void TearDown()
    {
        Assert.That(_graph.Violations, Is.Empty);
        _graph.Dispose();
    }

    private static StorageKey Key(string name = "000000000001.alhistory") => StorageKey.Of("streams", "abc", name);

    private static byte[] Bytes(int length, int seed = 1)
    {
        byte[] bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    private static OneDriveFailure FailureOf(Exception exception) =>
        exception is StorageUnavailableException { InnerException: OneDriveException inner } ? inner.Failure
            : exception is OneDriveException direct ? direct.Failure
            : throw new AssertionException($"Unexpected exception {exception}");

    // ---- 7. App folder ------------------------------------------------------------------------------------------

    [Test]
    public async Task ResolvesTheAppFolderAndRejectsADifferentConnectedLocation()
    {
        OneDriveAppFolder folder = await _graph.Storage().ResolveAppFolderAsync(CancellationToken.None);
        Assert.That(folder, Is.EqualTo(new OneDriveAppFolder("drive-1", _graph.AppRootId)));
        Assert.That(_graph.Requests.Single().Uri.AbsolutePath, Is.EqualTo("/v1.0/me/drive/special/approot"));

        OneDriveStorage other = _graph.Storage(options: new() { ExpectedDriveId = "drive-2", ExpectedAppFolderId = _graph.AppRootId });
        OneDriveException error = Assert.ThrowsAsync<OneDriveException>(() => other.ResolveAppFolderAsync(CancellationToken.None))!;
        Assert.That(error.Failure, Is.EqualTo(OneDriveFailure.RootUnavailable));
        StorageUnavailableException wrapped = Assert.ThrowsAsync<StorageUnavailableException>(
            () => other.ListAsync(null, CancellationToken.None))!;
        Assert.That(FailureOf(wrapped), Is.EqualTo(OneDriveFailure.RootUnavailable));
    }

    // ---- 8. Folders ---------------------------------------------------------------------------------------------

    [Test]
    public async Task ConcurrentInitializationConvergesOnOneFolderPerName()
    {
        OneDriveStorage first = _graph.Storage(), second = _graph.Storage();
        // A rival device creates each folder between this device's existence assumption and its create request.
        _graph.Intercept = request =>
        {
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/children", StringComparison.Ordinal)
                && !_graph.Exists("sync"))
                _graph.PutFolder("sync");
            return null;
        };
        PublishOutcome[] outcomes = await Task.WhenAll(
            first.PublishIfAbsentAsync(Key("a.json"), new MemoryStream([1]), CancellationToken.None),
            second.PublishIfAbsentAsync(Key("b.json"), new MemoryStream([2]), CancellationToken.None));
        Assert.That(outcomes, Is.All.EqualTo(PublishOutcome.Created));
        Assert.That(_graph.Paths(), Is.EqualTo(new[] { "sync", "sync/streams", "sync/streams/abc", "sync/streams/abc/a.json",
            "sync/streams/abc/b.json" }));
    }

    [Test]
    public void AFolderNameOccupiedByAFileIsInvalidStorage()
    {
        _graph.PutFolder("sync");
        _graph.PutFile("sync/streams", [1]);
        Assert.ThrowsAsync<InvalidDataException>(
            () => _graph.Storage().PublishIfAbsentAsync(Key(), new MemoryStream([1]), CancellationToken.None));
    }

    // ---- 9 and 10. Listing ----------------------------------------------------------------------------------------

    [Test]
    public async Task ListingFollowsEveryPageAndIgnoresUnsupportedEntries()
    {
        _graph.PageSize = 2;
        _graph.PutFolder("sync");
        _graph.PutFolder("sync/streams");
        for (int i = 0; i < 7; i++)
            _graph.PutFile($"sync/streams/{i:D12}.json", new byte[i]);
        _graph.PutFolder("sync/streams/folder");
        _graph.PutFile("sync/streams/.hidden", [1]);
        _graph.PutFile("sync/streams/name with space", [1]);

        IReadOnlyList<StorageEntry> entries = await _graph.Storage().ListAsync(StorageKey.Of("streams"), CancellationToken.None);
        Assert.That(entries, Has.Count.EqualTo(8));
        Assert.That(entries.Where(entry => !entry.IsFolder).Select(entry => entry.Length), Is.EquivalentTo(new long?[] { 0, 1, 2, 3, 4, 5, 6 }));
        Assert.That(entries.Single(entry => entry.IsFolder).Name, Is.EqualTo("folder"));
        Assert.That(_graph.Requests.Count(request => request.Uri.AbsolutePath.EndsWith("/children", StringComparison.Ordinal)), Is.EqualTo(5));
    }

    [Test]
    public void AnIncompleteListingIsNeverReportedAsComplete()
    {
        _graph.PageSize = 2;
        _graph.PutFolder("sync");
        for (int i = 0; i < 5; i++)
            _graph.PutFile($"sync/{i}.json", [1]);
        _graph.Intercept = request => request.RequestUri!.Query.Contains("skiptoken", StringComparison.Ordinal)
            ? FakeGraph.Error(HttpStatusCode.NotFound, "itemNotFound") : null;
        Assert.ThrowsAsync<StorageUnavailableException>(() => _graph.Storage().ListAsync(null, CancellationToken.None));

        _graph.Intercept = request => request.RequestUri!.Query.Contains("skiptoken", StringComparison.Ordinal)
            ? FakeGraph.Error(HttpStatusCode.ServiceUnavailable, "serviceNotAvailable") : null;
        Assert.ThrowsAsync<StorageUnavailableException>(() => _graph.Storage().ListAsync(null, CancellationToken.None));
    }

    [Test]
    public void AContinuationLinkOutsideGraphIsRejected()
    {
        _graph.PutFolder("sync");
        _graph.Intercept = request => request.RequestUri!.AbsolutePath.EndsWith("/children", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"value":[],"@odata.nextLink":"https://evil.example.test/v1.0/steal"}""")
            }
            : null;
        StorageUnavailableException error = Assert.ThrowsAsync<StorageUnavailableException>(
            () => _graph.Storage().ListAsync(null, CancellationToken.None))!;
        Assert.That(FailureOf(error), Is.EqualTo(OneDriveFailure.Protocol));
        Assert.That(_graph.Requests.Any(request => request.Uri.Host.Contains("evil", StringComparison.Ordinal)), Is.False);
    }

    [Test]
    public async Task AMissingChildFolderIsEmptyButAnUnavailableRootFails()
    {
        Assert.That(await _graph.Storage().ListAsync(null, CancellationToken.None), Is.Empty);
        Assert.That(await _graph.Storage().ListAsync(StorageKey.Of("streams", "abc"), CancellationToken.None), Is.Empty);

        _graph.RootStatus = HttpStatusCode.NotFound;
        Assert.That(FailureOf(Assert.ThrowsAsync<StorageUnavailableException>(
            () => _graph.Storage().ListAsync(null, CancellationToken.None))!), Is.EqualTo(OneDriveFailure.RootUnavailable));
        _graph.RootStatus = HttpStatusCode.Forbidden;
        Assert.That(FailureOf(Assert.ThrowsAsync<StorageUnavailableException>(
            () => _graph.Storage().ListAsync(null, CancellationToken.None))!), Is.EqualTo(OneDriveFailure.PermissionDenied));
    }

    [Test]
    public void RefusedAppFolderGrantsAndQuotaCodesAreClassifiedFromBothErrorLevels()
    {
        // Reported for newly consented personal-account app-folder grants (OneDrive/onedrive-api-docs#1929).
        _graph.Intercept = _ => FakeGraph.Error(HttpStatusCode.Forbidden, "accessDenied", innerCode: "serviceReadOnly");
        OneDriveException refused = Assert.ThrowsAsync<OneDriveException>(
            () => _graph.Storage().ResolveAppFolderAsync(CancellationToken.None))!;
        Assert.That(refused.Failure, Is.EqualTo(OneDriveFailure.PermissionDenied));
        Assert.That(refused.ErrorCode, Is.EqualTo("serviceReadOnly"));
        Assert.That(refused.Message, Does.Contain("accessDenied, serviceReadOnly").And.Contain("onedrive.md"));

        _graph.Intercept = _ => FakeGraph.Error(HttpStatusCode.Forbidden, "quotaLimitReached", innerCode: "other");
        Assert.That(FailureOf(Assert.ThrowsAsync<StorageUnavailableException>(
            () => _graph.Storage().ListAsync(null, CancellationToken.None))!), Is.EqualTo(OneDriveFailure.QuotaExceeded));
    }

    // ---- 11 to 14. Reads ----------------------------------------------------------------------------------------

    [Test]
    public async Task AMissingFileIsNullButAuthorizationFailuresAreErrors()
    {
        Assert.That(await _graph.Storage().OpenReadAsync(Key(), CancellationToken.None), Is.Null);

        _graph.PutFolder("sync");
        _graph.PutFile("sync/x.json", [1]);
        _graph.Intercept = request => request.RequestUri!.AbsolutePath.EndsWith("/content", StringComparison.Ordinal)
            ? FakeGraph.Error(HttpStatusCode.Forbidden, "accessDenied") : null;
        Assert.That(FailureOf(Assert.ThrowsAsync<StorageUnavailableException>(
            () => _graph.Storage().OpenReadAsync(StorageKey.Of("x.json"), CancellationToken.None))!),
            Is.EqualTo(OneDriveFailure.PermissionDenied));
    }

    [Test]
    public void AnExpiredTokenIsRefreshedOnceAndThenRequiresSignIn()
    {
        StaticTokens tokens = new("stale") { RefreshedToken = "token-1" };
        Assert.DoesNotThrowAsync(() => _graph.Storage(tokens).ListAsync(null, CancellationToken.None));
        Assert.That(tokens.ForcedRefreshes, Is.EqualTo(1));

        StaticTokens revoked = new("stale") { RefreshedToken = "still-stale" };
        StorageUnavailableException error = Assert.ThrowsAsync<StorageUnavailableException>(
            () => _graph.Storage(revoked).ListAsync(null, CancellationToken.None))!;
        Assert.That(FailureOf(error), Is.EqualTo(OneDriveFailure.AuthenticationRequired));
        Assert.That(revoked.ForcedRefreshes, Is.EqualTo(1));
    }

    [Test]
    public async Task DownloadsStreamThroughTheRedirectWithoutTheBearerToken()
    {
        byte[] content = Bytes(5 * 1024 * 1024);
        _graph.PutFolder("sync");
        _graph.PutFile("sync/big.alhistory", content);

        await using (Stream stream = (await _graph.Storage().OpenReadAsync(StorageKey.Of("big.alhistory"), CancellationToken.None))!)
        {
            Assert.That(_graph.DownloadedBytes, Is.LessThan(content.Length), "The archive was buffered before it was read.");
            using MemoryStream copy = new();
            await stream.CopyToAsync(copy);
            Assert.That(copy.ToArray(), Is.EqualTo(content));
        }
        FakeGraph.RecordedRequest download = _graph.Requests.Single(request => request.Uri.Host == FakeGraph.DownloadHost);
        Assert.That(download.Authorized, Is.False);
    }

    [Test]
    public void ARedirectToAnInsecureLocationIsRefused()
    {
        _graph.PutFolder("sync");
        _graph.PutFile("sync/x.json", [1]);
        _graph.Intercept = request =>
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith("/content", StringComparison.Ordinal))
                return null;
            HttpResponseMessage response = new(HttpStatusCode.Found);
            response.Headers.Location = new Uri("http://download.example.test/x");
            return response;
        };
        Assert.ThrowsAsync<StorageUnavailableException>(
            () => _graph.Storage().OpenReadAsync(StorageKey.Of("x.json"), CancellationToken.None));
        Assert.That(_graph.Requests.Any(request => request.Uri.Host == FakeGraph.DownloadHost), Is.False);
    }

    [Test]
    public async Task EveryRequestStaysInsideTheCollection()
    {
        Assert.Throws<ArgumentException>(() => StorageKey.Of("..", "x"));
        Assert.Throws<ArgumentException>(() => StorageKey.Of("a/b"));
        Assert.Throws<ArgumentException>(() => _graph.Storage(options: new() { Collection = ".." }));

        OneDriveStorage storage = _graph.Storage();
        await storage.PublishIfAbsentAsync(Key(), new MemoryStream([1, 2]), CancellationToken.None);
        await storage.ListAsync(StorageKey.Of("streams"), CancellationToken.None);
        await storage.OpenReadAsync(Key(), CancellationToken.None);
        foreach (FakeGraph.RecordedRequest request in _graph.Requests.Where(request => request.Uri.Host == FakeGraph.GraphHost))
        {
            string path = Uri.UnescapeDataString(request.Uri.AbsolutePath);
            Assert.That(path, Is.EqualTo("/v1.0/me/drive/special/approot").Or.EqualTo("/v1.0/me/drive/special/approot/children")
                .Or.StartsWith("/v1.0/me/drive/special/approot:/sync/").Or.StartsWith("/v1.0/me/drive/special/approot:/sync:"));
        }
    }

    // ---- 15 to 21. Publication ------------------------------------------------------------------------------------

    [Test]
    public async Task PublishesAnAbsentObjectAndNeverReplacesAnExistingOne()
    {
        OneDriveStorage storage = _graph.Storage();
        Assert.That(await storage.PublishIfAbsentAsync(Key(), new MemoryStream([1, 2, 3]), CancellationToken.None),
            Is.EqualTo(PublishOutcome.Created));
        Assert.That(await storage.PublishIfAbsentAsync(Key(), new MemoryStream([9, 9]), CancellationToken.None),
            Is.EqualTo(PublishOutcome.AlreadyExists));
        Assert.That(_graph.File("sync/streams/abc/000000000001.alhistory"), Is.EqualTo(new byte[] { 1, 2, 3 }));
        Assert.That(_graph.Requests.Any(request => request.Method == HttpMethod.Put && request.Uri.Host == FakeGraph.GraphHost), Is.False,
            "Overwrite-capable simple uploads must not be used.");
        Assert.That(_graph.OpenSessions, Is.Zero);
    }

    [Test]
    public async Task ARivalCommittingFirstWinsAndIsReportedAsExisting()
    {
        _graph.BeforeCommit = path =>
        {
            _graph.BeforeCommit = null;
            _graph.PutFile(path, [7, 7, 7]);
        };
        Assert.That(await _graph.Storage().PublishIfAbsentAsync(Key(), new MemoryStream([1, 2, 3]), CancellationToken.None),
            Is.EqualTo(PublishOutcome.AlreadyExists));
        Assert.That(_graph.File("sync/streams/abc/000000000001.alhistory"), Is.EqualTo(new byte[] { 7, 7, 7 }));
        Assert.That(_graph.OpenSessions, Is.Zero, "The losing session is cancelled.");
    }

    [Test]
    public async Task SimultaneousPublishersCreateExactlyOneObject()
    {
        byte[] a = Bytes(3 * Chunk, 1), b = Bytes(3 * Chunk, 2);
        OneDriveStorageOptions options = new() { ChunkSize = Chunk };
        PublishOutcome[] outcomes = await Task.WhenAll(
            Task.Run(() => _graph.Storage(options: options).PublishIfAbsentAsync(Key(), new MemoryStream(a), CancellationToken.None)),
            Task.Run(() => _graph.Storage(options: options).PublishIfAbsentAsync(Key(), new MemoryStream(b), CancellationToken.None)));
        Assert.That(outcomes, Is.EquivalentTo(new[] { PublishOutcome.Created, PublishOutcome.AlreadyExists }));
        Assert.That(_graph.File("sync/streams/abc/000000000001.alhistory"), Is.EqualTo(outcomes[0] == PublishOutcome.Created ? a : b));
        Assert.That(_graph.CommittedUploads, Is.EqualTo(1));
    }

    [Test]
    public void AnInterruptedUploadExposesNoObject()
    {
        int puts = 0;
        _graph.Intercept = request => request.Method == HttpMethod.Put && ++puts >= 2
            ? throw new HttpRequestException("Simulated network loss.")
            : null;
        Assert.That(FailureOf(Assert.ThrowsAsync<StorageUnavailableException>(() => _graph.Storage(options: new() { ChunkSize = Chunk })
            .PublishIfAbsentAsync(Key(), new MemoryStream(Bytes(3 * Chunk)), CancellationToken.None))!), Is.EqualTo(OneDriveFailure.Network));
        Assert.That(_graph.Exists("sync/streams/abc/000000000001.alhistory"), Is.False);
        Assert.That(_graph.OpenSessions, Is.Zero);
    }

    [Test]
    public void AFailingNonSeekableSourceIsStagedAndNeverPublished()
    {
        string staging = Path.Combine(Path.GetTempPath(), "ArtisanLogbook.OneDrive.Tests", Guid.NewGuid().ToString("N"));
        Assert.ThrowsAsync<StorageUnavailableException>(() => _graph.Storage(options: new() { StagingDirectory = staging })
            .PublishIfAbsentAsync(Key(), new FailingAfterStream(new MemoryStream(Bytes(Chunk)), 1000), CancellationToken.None));
        Assert.That(_graph.Requests.Any(request => request.Uri.AbsolutePath.EndsWith("createUploadSession", StringComparison.Ordinal)), Is.False);
        Assert.That(Directory.GetFiles(staging), Is.Empty, "The staged copy is deleted.");
        Directory.Delete(staging);
    }

    [Test]
    public async Task LargeArchivesUploadInAlignedSequentialFragments()
    {
        byte[] content = Bytes(25 * 1024 * 1024 + 12345);
        OneDriveStorage storage = _graph.Storage();
        // A non-seekable source exercises the bounded disk staging path as well.
        Assert.That(await storage.PublishIfAbsentAsync(Key(), new FailingAfterStream(new MemoryStream(content), long.MaxValue),
            CancellationToken.None), Is.EqualTo(PublishOutcome.Created));
        Assert.That(_graph.File("sync/streams/abc/000000000001.alhistory"), Is.EqualTo(content));
        Assert.That(_graph.Requests.Count(request => request.Uri.Host == FakeGraph.UploadHost && request.Method == HttpMethod.Put),
            Is.EqualTo(3));
        Assert.That(_graph.Requests.Where(request => request.Uri.Host == FakeGraph.UploadHost).Select(request => request.Authorized),
            Is.All.False);
    }

    [Test]
    public async Task FailedFragmentsResumeFromTheServerReportedRange()
    {
        int puts = 0;
        _graph.Intercept = request =>
        {
            if (request.Method != HttpMethod.Put)
                return null;
            return ++puts switch
            {
                2 => FakeGraph.Error(HttpStatusCode.ServiceUnavailable, "serviceNotAvailable"),
                3 => throw new HttpRequestException("Simulated reset."),
                _ => null
            };
        };
        byte[] content = Bytes(4 * Chunk);
        Assert.That(await _graph.Storage(options: new() { ChunkSize = Chunk })
            .PublishIfAbsentAsync(Key(), new MemoryStream(content), CancellationToken.None), Is.EqualTo(PublishOutcome.Created));
        Assert.That(_graph.File("sync/streams/abc/000000000001.alhistory"), Is.EqualTo(content));
        Assert.That(_graph.Requests.Count(request => request.Method == HttpMethod.Get && request.Uri.Host == FakeGraph.UploadHost),
            Is.EqualTo(2), "Each failure queries nextExpectedRanges.");
    }

    [Test]
    public async Task AnExpiredSessionRestartsTheTransferFromTheSameBytes()
    {
        int puts = 0;
        _graph.Intercept = request =>
        {
            if (request.Method == HttpMethod.Put && ++puts == 2)
                _graph.ExpireSessions();
            return null;
        };
        byte[] content = Bytes(3 * Chunk);
        Assert.That(await _graph.Storage(options: new() { ChunkSize = Chunk })
            .PublishIfAbsentAsync(Key(), new MemoryStream(content), CancellationToken.None), Is.EqualTo(PublishOutcome.Created));
        Assert.That(_graph.File("sync/streams/abc/000000000001.alhistory"), Is.EqualTo(content));
        Assert.That(_graph.Requests.Count(request => request.Uri.AbsolutePath.EndsWith("createUploadSession", StringComparison.Ordinal)),
            Is.EqualTo(2));
    }

    [Test]
    public void SessionsThatKeepExpiringFailWithoutPublishing()
    {
        _graph.Intercept = request =>
        {
            if (request.Method == HttpMethod.Put)
                _graph.ExpireSessions();
            return null;
        };
        Assert.That(FailureOf(Assert.ThrowsAsync<StorageUnavailableException>(() => _graph.Storage(options: new() { ChunkSize = Chunk })
            .PublishIfAbsentAsync(Key(), new MemoryStream(Bytes(2 * Chunk)), CancellationToken.None))!),
            Is.EqualTo(OneDriveFailure.UploadSessionInvalid));
        Assert.That(_graph.Exists("sync/streams/abc/000000000001.alhistory"), Is.False);
    }

    [Test]
    public async Task ALostFinalResponseDiscoversTheCommittedObjectWithoutOverwriting()
    {
        _graph.LoseNextCommitResponse = true;
        byte[] content = Bytes(2 * Chunk);
        Assert.That(await _graph.Storage(options: new() { ChunkSize = Chunk })
            .PublishIfAbsentAsync(Key(), new MemoryStream(content), CancellationToken.None), Is.EqualTo(PublishOutcome.AlreadyExists));
        Assert.That(_graph.CommittedUploads, Is.EqualTo(1));
        Assert.That(_graph.File("sync/streams/abc/000000000001.alhistory"), Is.EqualTo(content));
    }

    // ---- 22 to 25. Failures ---------------------------------------------------------------------------------------

    [Test]
    public void QuotaExhaustionIsReportedBeforeAnyBytesAreSent()
    {
        _graph.QuotaRemaining = 10;
        Assert.That(FailureOf(Assert.ThrowsAsync<StorageUnavailableException>(() => _graph.Storage()
            .PublishIfAbsentAsync(Key(), new MemoryStream(new byte[11]), CancellationToken.None))!), Is.EqualTo(OneDriveFailure.QuotaExceeded));
        Assert.That(_graph.Requests.Any(request => request.Uri.Host == FakeGraph.UploadHost), Is.False);
    }

    [Test]
    public async Task ThrottlingHonoursRetryAfterInBothFormats()
    {
        int calls = 0;
        DateTimeOffset now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        _graph.Intercept = request =>
        {
            if (request.RequestUri!.Host != FakeGraph.GraphHost)
                return null;
            switch (++calls)
            {
                case 1:
                    return FakeGraph.Error(HttpStatusCode.TooManyRequests, "activityLimitReached", TimeSpan.FromSeconds(7));
                case 2:
                    HttpResponseMessage response = FakeGraph.Error(HttpStatusCode.ServiceUnavailable, "serviceNotAvailable");
                    response.Headers.RetryAfter = new RetryConditionHeaderValue(now.AddSeconds(30));
                    return response;
                default:
                    return null;
            }
        };
        await _graph.Storage(options: new() { TimeProvider = new FixedTime(now) }).ListAsync(null, CancellationToken.None);
        Assert.That(_graph.Delays, Is.EqualTo(new[] { TimeSpan.FromSeconds(7), TimeSpan.FromSeconds(30) }));
    }

    [Test]
    public void ThrottlingBeyondTheRetryBudgetIsReportedWithoutWaiting()
    {
        _graph.Intercept = _ => FakeGraph.Error(HttpStatusCode.TooManyRequests, "activityLimitReached", TimeSpan.FromMinutes(10));
        Assert.That(FailureOf(Assert.ThrowsAsync<StorageUnavailableException>(
            () => _graph.Storage().ListAsync(null, CancellationToken.None))!), Is.EqualTo(OneDriveFailure.Throttled));
        Assert.That(_graph.Delays, Is.Empty);

        _graph.Intercept = _ => FakeGraph.Error(HttpStatusCode.BadGateway, "generalException");
        Assert.That(FailureOf(Assert.ThrowsAsync<StorageUnavailableException>(
            () => _graph.Storage(options: new() { MaxAttempts = 3 }).ListAsync(null, CancellationToken.None))!),
            Is.EqualTo(OneDriveFailure.Server));
        Assert.That(_graph.Requests, Has.Count.EqualTo(4), "One throttled request plus three bounded attempts.");
    }

    [Test]
    public void CancellationStopsUploadsAndDiscardsTheSession()
    {
        using CancellationTokenSource cancellation = new();
        int puts = 0;
        _graph.Intercept = request =>
        {
            if (request.Method == HttpMethod.Put && ++puts == 2)
                cancellation.Cancel();
            return null;
        };
        Assert.CatchAsync<OperationCanceledException>(() => _graph.Storage(options: new() { ChunkSize = Chunk })
            .PublishIfAbsentAsync(Key(), new MemoryStream(Bytes(4 * Chunk)), cancellation.Token));
        Assert.That(_graph.Exists("sync/streams/abc/000000000001.alhistory"), Is.False);
        Assert.That(_graph.OpenSessions, Is.Zero);
    }

    [Test]
    public async Task CancellationStopsDownloads()
    {
        _graph.PutFolder("sync");
        _graph.PutFile("sync/x.json", [1]);
        using CancellationTokenSource cancelled = new();
        await cancelled.CancelAsync();
        Assert.CatchAsync<OperationCanceledException>(() => _graph.Storage().OpenReadAsync(StorageKey.Of("x.json"), cancelled.Token));
    }

    [Test]
    public async Task FailuresNeverRevealTokensOrPreauthenticatedUrls()
    {
        List<Exception> failures = [];
        async Task Capture(Func<Task> action)
        {
            try { await action(); }
            catch (Exception exception) { failures.Add(exception); }
        }
        StaticTokens tokens = new("token-1");
        _graph.Intercept = request => request.Method == HttpMethod.Put ? throw new HttpRequestException(
            $"Connection to {request.RequestUri} failed.") : null;
        await Capture(() => _graph.Storage(tokens, new() { ChunkSize = Chunk })
            .PublishIfAbsentAsync(Key(), new MemoryStream(Bytes(2 * Chunk)), CancellationToken.None));
        _graph.Intercept = null;
        _graph.AcceptedTokens.Clear();
        await Capture(() => _graph.Storage(tokens).ListAsync(null, CancellationToken.None));
        _graph.AcceptedTokens.Add("token-1");
        _graph.QuotaRemaining = 0;
        await Capture(() => _graph.Storage(tokens).PublishIfAbsentAsync(Key("q.json"), new MemoryStream([1]), CancellationToken.None));

        Assert.That(failures, Has.Count.EqualTo(3));
        foreach (Exception failure in failures)
        {
            for (Exception? current = failure; current is not null && current is not HttpRequestException; current = current.InnerException)
                Assert.That(current.Message, Does.Not.Contain(FakeGraph.SecretMarker).And.Not.Contain("token-1"), current.GetType().Name);
        }
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
