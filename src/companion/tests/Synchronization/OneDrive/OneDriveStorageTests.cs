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

    [Test]
    public async Task FreshProviderPublishesIntoExistingNestedFoldersDespiteObservedMetadataFailure()
    {
        OneDriveStorage first = _graph.Storage();
        Assert.That(await first.PublishIfAbsentAsync(Key(), new MemoryStream([1]), CancellationToken.None),
            Is.EqualTo(PublishOutcome.Created));

        using HttpClient client = new(_graph, disposeHandler: false);
        using HttpRequestMessage legacy = new(HttpMethod.Get,
            new Uri(_graph.BaseAddress, $"drives/drive-1/items/{_graph.IdOf("sync")}:/streams/abc:?$select=id,name,size,file,folder"));
        legacy.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "token-1");
        using HttpResponseMessage failure = await client.SendAsync(legacy);
        Assert.That(failure.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await failure.Content.ReadAsStringAsync(), Does.Contain("microsoft.graph.driveItemStream"));

        _graph.PageSize = 1;
        _graph.PutFolder("sync/streams/aaa");
        _graph.PutFile("sync/streams/abc/000000000000.alhistory", [3]);
        OneDriveStorage fresh = _graph.Storage();
        Assert.That(await fresh.PublishIfAbsentAsync(Key("000000000002.alhistory"), new MemoryStream([2]), CancellationToken.None),
            Is.EqualTo(PublishOutcome.Created));
        Assert.That(await fresh.PublishIfAbsentAsync(Key(), new MemoryStream([9]), CancellationToken.None),
            Is.EqualTo(PublishOutcome.AlreadyExists));
        Assert.That(_graph.File("sync/streams/abc/000000000001.alhistory"), Is.EqualTo(new byte[] { 1 }));
    }

    [Test]
    public void AFileOccupyingAnExistingNestedFolderIsRejected()
    {
        _graph.PutFolder("sync");
        _graph.PutFolder("sync/streams");
        _graph.PutFile("sync/streams/abc", [1]);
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
        StorageUnavailableException missing = Assert.ThrowsAsync<StorageUnavailableException>(
            () => _graph.Storage().ListAsync(null, CancellationToken.None))!;
        Assert.That(FailureOf(missing), Is.EqualTo(OneDriveFailure.RootUnavailable));
        Assert.That(missing.Kind, Is.EqualTo(StorageFailureKind.RootUnavailable));
        _graph.RootStatus = HttpStatusCode.Forbidden;
        StorageUnavailableException denied = Assert.ThrowsAsync<StorageUnavailableException>(
            () => _graph.Storage().ListAsync(null, CancellationToken.None))!;
        Assert.That(FailureOf(denied), Is.EqualTo(OneDriveFailure.PermissionDenied));
        Assert.That(denied.Kind, Is.EqualTo(StorageFailureKind.PermissionDenied));
    }

    // ---- Pinned app-folder identity ---------------------------------------------------------------------------

    private const string Published = "sync/streams/abc/000000000001.alhistory";

    private async Task<OneDriveStorage> PublishedStorageAsync()
    {
        OneDriveStorage storage = _graph.Storage(options: new() { ExpectedDriveId = "drive-1", ExpectedAppFolderId = "approot-1" });
        await storage.PublishIfAbsentAsync(Key(), new MemoryStream([1, 2, 3]), CancellationToken.None);
        return storage;
    }

    private static void AssertRootUnavailable(Func<Task> operation) =>
        Assert.That(FailureOf(Assert.CatchAsync(operation)!), Is.EqualTo(OneDriveFailure.RootUnavailable));

    [Test]
    public async Task ARootThatDisappearsAfterResolutionIsUnavailableNeverEmptyOrRecreated()
    {
        OneDriveStorage storage = await PublishedStorageAsync();
        _graph.DeleteAppFolder();

        AssertRootUnavailable(() => storage.ListAsync(StorageKey.Of("streams"), CancellationToken.None));
        AssertRootUnavailable(() => storage.ListAsync(null, CancellationToken.None));
        AssertRootUnavailable(() => storage.OpenReadAsync(Key(), CancellationToken.None));
        AssertRootUnavailable(() => storage.PublishIfAbsentAsync(Key("000000000002.alhistory"), new MemoryStream([4]), CancellationToken.None));
        Assert.That(_graph.Paths(), Is.Empty, "Nothing is written or recreated, and the alias is not consulted again.");
        Assert.That(_graph.Requests.Count(request => request.Uri.AbsolutePath.Contains("special/approot", StringComparison.Ordinal)),
            Is.EqualTo(1));

        // Before any collection existed: the missing folder is only empty while the pinned root itself still exists.
        _graph.DeleteAppFolder();
        OneDriveStorage fresh = _graph.Storage();
        Assert.That(await fresh.ListAsync(null, CancellationToken.None), Is.Empty);
        _graph.DeleteAppFolder();
        AssertRootUnavailable(() => fresh.ListAsync(null, CancellationToken.None));
    }

    [Test]
    public async Task AnAliasResolvingToAnotherRootDoesNotRedirectTheProvider()
    {
        OneDriveStorage storage = await PublishedStorageAsync();
        string detached = _graph.ReplaceAppFolder();

        // The same provider keeps addressing the folder it verified; the replacement receives nothing.
        await using (Stream? read = await storage.OpenReadAsync(Key(), CancellationToken.None))
            Assert.That(read, Is.Not.Null);
        Assert.That(await storage.PublishIfAbsentAsync(Key("000000000002.alhistory"), new MemoryStream([4]), CancellationToken.None),
            Is.EqualTo(PublishOutcome.Created));
        Assert.That(await storage.ListAsync(StorageKey.Of("streams", "abc"), CancellationToken.None), Has.Count.EqualTo(2));
        Assert.That(_graph.Paths(), Has.All.StartWith(detached));
        Assert.That(_graph.Exists($"{detached}/sync/streams/abc/000000000002.alhistory"), Is.True);

        // A later provider bound to the original folder refuses the replacement before touching it.
        OneDriveStorage later = _graph.Storage(options: new() { ExpectedDriveId = "drive-1", ExpectedAppFolderId = "approot-1" });
        AssertRootUnavailable(() => later.ListAsync(null, CancellationToken.None));
        AssertRootUnavailable(() => later.PublishIfAbsentAsync(Key("000000000003.alhistory"), new MemoryStream([5]), CancellationToken.None));
        Assert.That(_graph.Paths(), Has.All.StartWith(detached));
    }

    [Test]
    public async Task AReplacedOrRemovedCollectionIsUnavailableAndNeverRecreatedImplicitly()
    {
        OneDriveStorage storage = await PublishedStorageAsync();
        _graph.Delete("sync");
        _graph.PutFolder("sync");
        AssertRootUnavailable(() => storage.ListAsync(StorageKey.Of("streams"), CancellationToken.None));
        AssertRootUnavailable(() => storage.OpenReadAsync(Key(), CancellationToken.None));

        _graph.Delete("sync");
        AssertRootUnavailable(() => storage.ListAsync(null, CancellationToken.None));
        AssertRootUnavailable(() => storage.PublishIfAbsentAsync(Key("000000000002.alhistory"), new MemoryStream([4]), CancellationToken.None));
        Assert.That(_graph.Paths(), Is.Empty);
    }

    [TestCase(true, TestName = "AReplacementCollectionWithMatchingPathsIsNeverAddressed(original moved)")]
    [TestCase(false, TestName = "AReplacementCollectionWithMatchingPathsIsNeverAddressed(original deleted)")]
    public async Task AReplacementCollectionWithMatchingPathsIsNeverAddressed(bool keepOriginal)
    {
        OneDriveStorage storage = await PublishedStorageAsync();
        // A folder of the same name with the same child paths and content: name-based requests would all succeed.
        _graph.ReplaceCollection(keepOriginal: keepOriginal);
        // Make the replacement observably different so any name-based read would be detected.
        _graph.PutFile(Published, [9, 9]);
        _graph.PutFile("sync/streams/abc/000000000009.alhistory", [9]);
        IReadOnlyDictionary<string, string> replacement = _graph.Snapshot("sync");
        int before = _graph.Requests.Count;

        if (keepOriginal)
        {
            // Reads stay on the pinned collection wherever it now lives; they never reach the replacement.
            Assert.That(await storage.ListAsync(StorageKey.Of("streams", "abc"), CancellationToken.None), Has.Count.EqualTo(1));
            await using Stream? read = await storage.OpenReadAsync(Key(), CancellationToken.None);
            using MemoryStream copy = new();
            await read!.CopyToAsync(copy);
            Assert.That(copy.ToArray(), Is.EqualTo(new byte[] { 1, 2, 3 }));
        }
        else
        {
            AssertRootUnavailable(() => storage.ListAsync(StorageKey.Of("streams", "abc"), CancellationToken.None));
            AssertRootUnavailable(() => storage.OpenReadAsync(Key(), CancellationToken.None));
        }
        // Writes are refused: the pinned collection is no longer the app folder's synchronization folder.
        AssertRootUnavailable(() => storage.PublishIfAbsentAsync(Key("000000000002.alhistory"), new MemoryStream([4]), CancellationToken.None));
        AssertRootUnavailable(() => storage.PublishIfAbsentAsync(StorageKey.Of("streams", "new", "x.json"), new MemoryStream([5]), CancellationToken.None));

        string[] replacementIds = [.. replacement.Values.Select(value => value[..value.IndexOf(':')])];
        Assert.That(_graph.Requests.Skip(before).Select(request => request.Uri.AbsolutePath),
            Has.None.Matches<string>(path => replacementIds.Any(id => path.Contains($"/items/{id}", StringComparison.Ordinal))),
            "No request addressed the replacement collection or its children by ID.");
        Assert.That(_graph.Snapshot("sync"), Is.EquivalentTo(replacement), "The replacement was not modified.");
        Assert.That(_graph.Paths().Where(path => path.EndsWith("000000000002.alhistory", StringComparison.Ordinal)
            || path.EndsWith("/new", StringComparison.Ordinal)), Is.Empty, "Nothing was written anywhere.");
        Assert.That(_graph.OpenSessions, Is.Zero);
    }

    [Test]
    public async Task AnInaccessibleRootIsAFailureNotAnAbsence()
    {
        OneDriveStorage storage = await PublishedStorageAsync();
        // A child lookup answers 404, but the anchor check is refused: the location is unavailable, not empty.
        _graph.Intercept = request =>
        {
            string path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
            if (request.RequestUri.Host != FakeGraph.GraphHost)
                return null;
            return path.EndsWith(":/sync:", StringComparison.Ordinal) || path.EndsWith("/items/approot-1", StringComparison.Ordinal)
                ? FakeGraph.Error(HttpStatusCode.Forbidden, "accessDenied")
                : FakeGraph.Error(HttpStatusCode.NotFound, "itemNotFound");
        };
        Assert.That(FailureOf(Assert.CatchAsync(() => storage.ListAsync(StorageKey.Of("streams", "zzz"), CancellationToken.None))!),
            Is.EqualTo(OneDriveFailure.PermissionDenied));
        Assert.That(FailureOf(Assert.CatchAsync(() => storage.OpenReadAsync(Key("missing.alhistory"), CancellationToken.None))!),
            Is.EqualTo(OneDriveFailure.PermissionDenied));

        _graph.Intercept = _ => FakeGraph.Error(HttpStatusCode.Forbidden, "accessDenied");
        Assert.That(FailureOf(Assert.CatchAsync(() => storage.ListAsync(null, CancellationToken.None))!),
            Is.EqualTo(OneDriveFailure.PermissionDenied));
    }

    [Test]
    public async Task GenuinelyAbsentChildrenStayEmptyOrNullInsideAnIntactRoot()
    {
        OneDriveStorage storage = await PublishedStorageAsync();
        Assert.That(await storage.ListAsync(StorageKey.Of("streams", "zzz"), CancellationToken.None), Is.Empty);
        Assert.That(await storage.OpenReadAsync(Key("000000000009.alhistory"), CancellationToken.None), Is.Null);
        Assert.That(await storage.OpenReadAsync(StorageKey.Of("missing", "x.json"), CancellationToken.None), Is.Null);
        Assert.That(_graph.File(Published), Is.EqualTo(new byte[] { 1, 2, 3 }));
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
        string collection = $"/v1.0/drives/drive-1/items/{_graph.IdOf("sync")}";
        foreach (FakeGraph.RecordedRequest request in _graph.Requests.Where(request => request.Uri.Host == FakeGraph.GraphHost))
        {
            string path = Uri.UnescapeDataString(request.Uri.AbsolutePath);
            Assert.That(path, Is.EqualTo("/v1.0/me/drive/special/approot")
                .Or.EqualTo("/v1.0/drives/drive-1/items/approot-1").Or.EqualTo("/v1.0/drives/drive-1/items/approot-1/children")
                .Or.EqualTo("/v1.0/drives/drive-1/items/approot-1:/sync:")
                .Or.EqualTo(collection).Or.StartsWith(collection + "/").Or.StartsWith(collection + ":/"));
        }
        Assert.That(_graph.Requests.Select(request => Uri.UnescapeDataString(request.Uri.AbsolutePath)),
            Has.None.StartWith("/v1.0/drives/drive-1/items/approot-1:/sync/"),
            "Once pinned, collection objects are addressed through the collection ID, not its name.");
        Assert.That(_graph.Requests.Count(request => request.Uri.AbsolutePath.Contains("special/approot", StringComparison.Ordinal)),
            Is.EqualTo(1), "The mutable alias is resolved once; everything else is addressed through the pinned folder.");
        Assert.That(_graph.Violations, Is.Empty);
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
    public void QuotaExhaustionIsReportedWhenTheFirstFragmentIsRejected()
    {
        _graph.QuotaRemaining = 10;
        Assert.That(FailureOf(Assert.ThrowsAsync<StorageUnavailableException>(() => _graph.Storage()
            .PublishIfAbsentAsync(Key(), new MemoryStream(new byte[11]), CancellationToken.None))!), Is.EqualTo(OneDriveFailure.QuotaExceeded));
        Assert.That(_graph.Exists("sync/streams/abc/000000000001.alhistory"), Is.False);
        Assert.That(_graph.OpenSessions, Is.Zero, "The rejected session is cancelled.");
    }

    [Test]
    public void QuotaExhaustionAtCommitLeavesNoObject()
    {
        _graph.BeforeCommit = _ => _graph.QuotaRemaining = 0;
        Assert.That(FailureOf(Assert.ThrowsAsync<StorageUnavailableException>(() => _graph.Storage(options: new() { ChunkSize = Chunk })
            .PublishIfAbsentAsync(Key(), new MemoryStream(Bytes(3 * Chunk)), CancellationToken.None))!), Is.EqualTo(OneDriveFailure.QuotaExceeded));
        Assert.That(_graph.Exists("sync/streams/abc/000000000001.alhistory"), Is.False);
        Assert.That(_graph.OpenSessions, Is.Zero);
    }

    [Test]
    public void AForbiddenQuotaFragmentIsNotMistakenForALostSession()
    {
        _graph.Intercept = request => request.Method == HttpMethod.Put
            ? FakeGraph.Error(HttpStatusCode.Forbidden, "quotaLimitReached") : null;
        Assert.That(FailureOf(Assert.ThrowsAsync<StorageUnavailableException>(() => _graph.Storage()
            .PublishIfAbsentAsync(Key(), new MemoryStream(new byte[11]), CancellationToken.None))!), Is.EqualTo(OneDriveFailure.QuotaExceeded));
        Assert.That(_graph.Requests.Count(request => request.Uri.AbsolutePath.EndsWith("/createUploadSession", StringComparison.Ordinal)),
            Is.EqualTo(1), "Quota exhaustion must not restart the upload session.");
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
        StorageUnavailableException throttled = Assert.ThrowsAsync<StorageUnavailableException>(
            () => _graph.Storage().ListAsync(null, CancellationToken.None))!;
        Assert.That(FailureOf(throttled), Is.EqualTo(OneDriveFailure.Throttled));
        Assert.That(throttled.Kind, Is.EqualTo(StorageFailureKind.Throttled));
        Assert.That(throttled.RetryAfter, Is.EqualTo(TimeSpan.FromMinutes(10)), "The required delay reaches the scheduler.");
        Assert.That(_graph.Delays, Is.Empty);

        _graph.Intercept = _ => FakeGraph.Error(HttpStatusCode.BadGateway, "generalException");
        Assert.That(FailureOf(Assert.ThrowsAsync<StorageUnavailableException>(
            () => _graph.Storage(options: new() { MaxAttempts = 3 }).ListAsync(null, CancellationToken.None))!),
            Is.EqualTo(OneDriveFailure.Server));
        Assert.That(_graph.Requests, Has.Count.EqualTo(4), "One throttled request plus three bounded attempts.");
    }

    [Test]
    public void FinalServerFailuresKeepTheirRequiredDelayInBothFormats()
    {
        DateTimeOffset now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        _graph.Intercept = _ => FakeGraph.Error(HttpStatusCode.BadGateway, "generalException", TimeSpan.FromHours(2));
        StorageUnavailableException gateway = Assert.ThrowsAsync<StorageUnavailableException>(
            () => _graph.Storage(options: new() { TimeProvider = new FixedTime(now), MaxAttempts = 1 }).ListAsync(null, CancellationToken.None))!;
        Assert.That((FailureOf(gateway), gateway.Kind, gateway.RetryAfter),
            Is.EqualTo((OneDriveFailure.Server, StorageFailureKind.Server, (TimeSpan?)TimeSpan.FromHours(2))),
            "A final 502 keeps a delay beyond any retry budget.");

        _graph.Intercept = _ => FakeGraph.Error(HttpStatusCode.BadGateway, "generalException", TimeSpan.FromSeconds(20));
        StorageUnavailableException exhausted = Assert.ThrowsAsync<StorageUnavailableException>(
            () => _graph.Storage(options: new() { MaxAttempts = 3 }).ListAsync(null, CancellationToken.None))!;
        Assert.That((exhausted.Kind, exhausted.RetryAfter), Is.EqualTo((StorageFailureKind.Server, (TimeSpan?)TimeSpan.FromSeconds(20))));
        Assert.That(_graph.Delays, Is.EqualTo(new[] { TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(20) }));

        _graph.Intercept = _ =>
        {
            HttpResponseMessage response = FakeGraph.Error(HttpStatusCode.GatewayTimeout, "gatewayTimeout");
            response.Headers.RetryAfter = new RetryConditionHeaderValue(now.AddSeconds(45));
            return response;
        };
        StorageUnavailableException timeout = Assert.ThrowsAsync<StorageUnavailableException>(
            () => _graph.Storage(options: new() { TimeProvider = new FixedTime(now), MaxAttempts = 2 })
                .ListAsync(null, CancellationToken.None))!;
        Assert.That((timeout.Kind, timeout.RetryAfter), Is.EqualTo((StorageFailureKind.Server, (TimeSpan?)TimeSpan.FromSeconds(45))),
            "The HTTP-date form survives the exhausted retry budget.");
    }

    [Test]
    public void PermanentlyRejectedRequestsAreNotRetried()
    {
        _graph.Intercept = _ => FakeGraph.Error(HttpStatusCode.BadRequest, "invalidRequest", TimeSpan.FromMinutes(5));
        StorageUnavailableException rejected = Assert.ThrowsAsync<StorageUnavailableException>(
            () => _graph.Storage().ListAsync(null, CancellationToken.None))!;
        Assert.That((FailureOf(rejected), rejected.Kind, rejected.RetryAfter),
            Is.EqualTo((OneDriveFailure.RequestRejected, StorageFailureKind.Rejected, (TimeSpan?)null)));
        Assert.That(rejected.Message, Does.Contain("HTTP 400, invalidRequest").And.Contain("repeating it will not help"));
        Assert.That(_graph.Requests, Has.Count.EqualTo(1));
        Assert.That(_graph.Delays, Is.Empty);
    }

    // ---- Upload retry budget and progress validation -------------------------------------------------------------

    private static HttpResponseMessage Accepted(params string[] ranges) =>
        new(HttpStatusCode.Accepted)
        {
            Content = new StringContent(new System.Text.Json.Nodes.JsonObject
            {
                ["nextExpectedRanges"] = new System.Text.Json.Nodes.JsonArray([.. ranges.Select(range => (System.Text.Json.Nodes.JsonNode?)range)])
            }.ToJsonString(), System.Text.Encoding.UTF8, "application/json")
        };

    private int Puts() => _graph.Requests.Count(request => request.Method == HttpMethod.Put);

    [TestCase(false)]
    [TestCase(true)]
    public async Task FragmentRetriesHonourRetryAfterWithinTheBudget(bool asDate)
    {
        DateTimeOffset now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        int puts = 0;
        _graph.Intercept = request =>
        {
            if (request.Method != HttpMethod.Put || ++puts != 2)
                return null;
            HttpResponseMessage response = FakeGraph.Error(HttpStatusCode.ServiceUnavailable, "serviceNotAvailable");
            response.Headers.RetryAfter = asDate ? new RetryConditionHeaderValue(now.AddSeconds(45)) : new RetryConditionHeaderValue(TimeSpan.FromSeconds(45));
            return response;
        };
        byte[] content = Bytes(3 * Chunk);
        Assert.That(await _graph.Storage(options: new() { ChunkSize = Chunk, TimeProvider = new FixedTime(now) })
            .PublishIfAbsentAsync(Key(), new MemoryStream(content), CancellationToken.None), Is.EqualTo(PublishOutcome.Created));
        Assert.That(_graph.Delays, Is.EqualTo(new[] { TimeSpan.FromSeconds(45) }));
        Assert.That(_graph.File(Published), Is.EqualTo(content));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void FragmentRetriesBeyondTheBudgetAreThrottledWithoutWaitingOrResending(bool asDate)
    {
        DateTimeOffset now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        _graph.Intercept = request =>
        {
            if (request.Method != HttpMethod.Put)
                return null;
            HttpResponseMessage response = FakeGraph.Error(HttpStatusCode.TooManyRequests, "activityLimitReached");
            response.Headers.RetryAfter = asDate ? new RetryConditionHeaderValue(now.AddMinutes(5)) : new RetryConditionHeaderValue(TimeSpan.FromMinutes(5));
            return response;
        };
        Assert.That(FailureOf(Assert.CatchAsync(() => _graph.Storage(options: new() { ChunkSize = Chunk, TimeProvider = new FixedTime(now) })
            .PublishIfAbsentAsync(Key(), new MemoryStream(Bytes(2 * Chunk)), CancellationToken.None))!), Is.EqualTo(OneDriveFailure.Throttled));
        Assert.That(_graph.Delays, Is.Empty, "A requested delay above the budget is never shortened.");
        Assert.That(Puts(), Is.EqualTo(1), "No further fragment is sent.");
        Assert.That(_graph.Requests.Count(request => request.Method == HttpMethod.Get && request.Uri.Host == FakeGraph.UploadHost), Is.Zero);
        Assert.That(_graph.Exists(Published), Is.False);
        Assert.That(_graph.OpenSessions, Is.Zero);
    }

    [Test]
    public void RepeatedIdenticalOffsetsAreBoundedAndNeverPublish()
    {
        _graph.Intercept = request => request.Method == HttpMethod.Put ? Accepted("0-") : null;
        Assert.That(FailureOf(Assert.CatchAsync(() => _graph.Storage(options: new() { ChunkSize = Chunk, MaxAttempts = 3, MaxSessionRestarts = 1 })
            .PublishIfAbsentAsync(Key(), new MemoryStream(Bytes(2 * Chunk)), CancellationToken.None))!),
            Is.EqualTo(OneDriveFailure.UploadSessionInvalid));
        Assert.That(Puts(), Is.EqualTo(2 * 3), "Each of the two sessions stops after its stall budget.");
        Assert.That(_graph.Requests.Count(request => request.Uri.AbsolutePath.EndsWith("createUploadSession", StringComparison.Ordinal)),
            Is.EqualTo(2));
        Assert.That(_graph.Exists(Published), Is.False);
        Assert.That(_graph.OpenSessions, Is.Zero);
    }

    [TestCase("abc")]
    [TestCase("-5")]
    [TestCase("12")]
    [TestCase("+0-")]
    [TestCase("10-5")]
    [TestCase("999999999-")]
    [TestCase("0-999999999")]
    public void MalformedOrOutOfRangeOffsetsAreProtocolErrors(string range)
    {
        _graph.Intercept = request => request.Method == HttpMethod.Put ? Accepted(range) : null;
        Assert.That(FailureOf(Assert.CatchAsync(() => _graph.Storage(options: new() { ChunkSize = Chunk })
            .PublishIfAbsentAsync(Key(), new MemoryStream(Bytes(2 * Chunk)), CancellationToken.None))!), Is.EqualTo(OneDriveFailure.Protocol));
        Assert.That(Puts(), Is.EqualTo(1));
        Assert.That(_graph.Exists(Published), Is.False);
        Assert.That(_graph.OpenSessions, Is.Zero);
    }

    [Test]
    public void TheServerReportedRangesAreValidatedAgainstThePayload()
    {
        static System.Text.Json.Nodes.JsonObject Status(System.Text.Json.Nodes.JsonNode? ranges) => new() { ["nextExpectedRanges"] = ranges };
        Assert.That(OneDriveStorage.NextExpected(Status(new System.Text.Json.Nodes.JsonArray("26-", "5-9")), 30), Is.EqualTo(5));
        Assert.That(OneDriveStorage.NextExpected(Status(new System.Text.Json.Nodes.JsonArray("29-29")), 30), Is.EqualTo(29));
        Assert.That(OneDriveStorage.NextExpected(new(), 30), Is.Null);
        Assert.That(OneDriveStorage.NextExpected(Status(new System.Text.Json.Nodes.JsonArray()), 30), Is.Null);
        Assert.Throws<OneDriveException>(() => OneDriveStorage.NextExpected(Status("0-"), 30));
        Assert.Throws<OneDriveException>(() => OneDriveStorage.NextExpected(Status(new System.Text.Json.Nodes.JsonArray(5)), 30));
        Assert.Throws<OneDriveException>(() => OneDriveStorage.NextExpected(Status(new System.Text.Json.Nodes.JsonArray("30-")), 30));
    }

    [Test]
    public async Task AReportedMissingRangeIsRetransmittedFromTheSameBytes()
    {
        int puts = 0;
        _graph.Intercept = request =>
        {
            if (request.Method != HttpMethod.Put)
                return null;
            return ++puts switch
            {
                // The service did not keep the second fragment and asks for it again.
                2 => Accepted($"{Chunk}-"),
                // A progress response without ranges is never assumed to mean progress: the session is queried.
                4 => new HttpResponseMessage(HttpStatusCode.Accepted) { Content = new StringContent("{}") },
                _ => null
            };
        };
        byte[] content = Bytes(4 * Chunk);
        Assert.That(await _graph.Storage(options: new() { ChunkSize = Chunk })
            .PublishIfAbsentAsync(Key(), new MemoryStream(content), CancellationToken.None), Is.EqualTo(PublishOutcome.Created));
        Assert.That(_graph.File(Published), Is.EqualTo(content));
        Assert.That(Puts(), Is.EqualTo(6));
        Assert.That(_graph.Requests.Count(request => request.Method == HttpMethod.Get && request.Uri.Host == FakeGraph.UploadHost),
            Is.EqualTo(1));
    }

    [Test]
    public void CancellationDuringNonProgressStopsAndDiscardsTheSession()
    {
        using CancellationTokenSource cancellation = new();
        int puts = 0;
        _graph.Intercept = request =>
        {
            if (request.Method != HttpMethod.Put)
                return null;
            if (++puts == 2)
                cancellation.Cancel();
            return Accepted("0-");
        };
        Assert.CatchAsync<OperationCanceledException>(() => _graph.Storage(options: new() { ChunkSize = Chunk })
            .PublishIfAbsentAsync(Key(), new MemoryStream(Bytes(2 * Chunk)), cancellation.Token));
        Assert.That(Puts(), Is.EqualTo(2));
        Assert.That(_graph.Exists(Published), Is.False);
        Assert.That(_graph.OpenSessions, Is.Zero);
    }

    [Test]
    public void ACompletionThatDoesNotMatchThePayloadIsNeverReportedAsCreated()
    {
        _graph.Intercept = request => request.Method == HttpMethod.Put
            ? new HttpResponseMessage(HttpStatusCode.Created)
            {
                Content = new StringContent("""{"id":"x","name":"000000000001.alhistory","size":"two"}""")
            }
            : null;
        Assert.That(FailureOf(Assert.CatchAsync(() => _graph.Storage()
            .PublishIfAbsentAsync(Key(), new MemoryStream([1, 2]), CancellationToken.None))!), Is.EqualTo(OneDriveFailure.Protocol));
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
