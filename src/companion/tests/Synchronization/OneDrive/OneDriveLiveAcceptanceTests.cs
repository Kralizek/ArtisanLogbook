using System.Security.Cryptography;

using ArtisanLogbook.RemoteStorage;
using ArtisanLogbook.RemoteStorage.OneDrive;

using NUnit.Framework;

namespace Tests.OneDrive;

/// <summary>
/// Opt-in checks against the real Microsoft Graph service for the live acceptance procedure in
/// docs/companion/onedrive.md. Run only explicitly, after 'sync onedrive login' in an isolated installation, with
/// ARTISANLOGBOOK_ONEDRIVE_LIVE_DIR set to that installation's 'onedrive' directory. Each run writes into a new
/// 'live-acceptance-*' collection beside (never inside) the synchronization collection.
/// </summary>
[TestFixture]
[Explicit("Requires a signed-in personal Microsoft account and network access.")]
[Category("LiveOneDrive")]
public sealed class OneDriveLiveAcceptanceTests
{
    private const string DirectoryVariable = "ARTISANLOGBOOK_ONEDRIVE_LIVE_DIR";
    private HttpClient _http = null!;
    private OneDriveStorage _storage = null!;

    [OneTimeSetUp]
    public async Task SignInSilently()
    {
        string? directory = Environment.GetEnvironmentVariable(DirectoryVariable);
        if (string.IsNullOrWhiteSpace(directory))
            Assert.Ignore($"Set {DirectoryVariable} to the 'onedrive' directory of a signed-in isolated installation.");
        OneDriveConnection connection = new OneDriveConnectionStore(directory).Load()
            ?? throw new InvalidOperationException("The directory has no OneDrive connection; run 'sync onedrive login' first.");
        OneDriveAuthentication authentication = await OneDriveAuthentication.CreateAsync(connection.ClientId,
            new OneDriveTokenCache(directory), new OneDriveAuthenticationOptions(), CancellationToken.None);
        _http = OneDriveStorage.CreateHttpClient();
        _storage = new OneDriveStorage(_http, authentication.ForAccount(connection.AccountId, connection.AccessMode), new OneDriveStorageOptions
        {
            ExpectedDriveId = connection.DriveId,
            ExpectedAppFolderId = connection.AppFolderId,
            Collection = $"live-acceptance-{DateTime.UtcNow:yyyyMMddHHmmss}",
            ChunkSize = 4 * OneDriveStorageOptions.ChunkAlignment
        });
        TestContext.Out.WriteLine($"Using app folder {connection.AppFolderId} on drive {connection.DriveId}.");
    }

    [OneTimeTearDown]
    public void Dispose() => _http?.Dispose();

    [Test]
    public async Task PublishedObjectsAreNeverReplaced()
    {
        StorageKey key = StorageKey.Of("immutability", "object.bin");
        byte[] original = RandomNumberGenerator.GetBytes(1000), other = RandomNumberGenerator.GetBytes(1000);
        Assert.That(await _storage.PublishIfAbsentAsync(key, new MemoryStream(original), CancellationToken.None),
            Is.EqualTo(PublishOutcome.Created));
        Assert.That(await _storage.PublishIfAbsentAsync(key, new MemoryStream(other), CancellationToken.None),
            Is.EqualTo(PublishOutcome.AlreadyExists));
        Assert.That(await ReadAsync(key), Is.EqualTo(original));
        Assert.That(await _storage.OpenReadAsync(StorageKey.Of("immutability", "absent.bin"), CancellationToken.None), Is.Null);
    }

    [Test]
    public async Task SimultaneousPublishersCreateExactlyOneObject()
    {
        StorageKey key = StorageKey.Of("race", "object.bin");
        byte[][] contents = [.. Enumerable.Range(0, 6).Select(_ => RandomNumberGenerator.GetBytes(3 * OneDriveStorageOptions.ChunkAlignment))];
        PublishOutcome[] outcomes = await Task.WhenAll(contents.Select(content =>
            Task.Run(() => _storage.PublishIfAbsentAsync(key, new MemoryStream(content), CancellationToken.None))));
        Assert.That(outcomes.Count(outcome => outcome == PublishOutcome.Created), Is.EqualTo(1));
        byte[] winner = contents[Array.IndexOf(outcomes, PublishOutcome.Created)];
        Assert.That(await ReadAsync(key), Is.EqualTo(winner));
        Assert.That((await _storage.ListAsync(StorageKey.Of("race"), CancellationToken.None)).Select(entry => entry.Name),
            Is.EqualTo(new[] { "object.bin" }), "No renamed or conflict copies were created.");
    }

    [Test]
    public async Task MultiFragmentObjectsRoundTrip()
    {
        StorageKey key = StorageKey.Of("large", "object.bin");
        byte[] content = RandomNumberGenerator.GetBytes(25 * 1024 * 1024 + 12345);
        Assert.That(await _storage.PublishIfAbsentAsync(key, new MemoryStream(content), CancellationToken.None),
            Is.EqualTo(PublishOutcome.Created));
        Assert.That((await _storage.ListAsync(StorageKey.Of("large"), CancellationToken.None)).Single().Length,
            Is.EqualTo(content.LongLength));
        Assert.That(await ReadAsync(key), Is.EqualTo(content));
    }

    [Test]
    public async Task ListingsFollowEveryPage()
    {
        StorageKey folder = StorageKey.Of("pages");
        await Parallel.ForEachAsync(Enumerable.Range(0, 205), new ParallelOptions { MaxDegreeOfParallelism = 4 }, async (i, token) =>
            await _storage.PublishIfAbsentAsync(StorageKey.Of("pages", $"{i:D4}.bin"), new MemoryStream([(byte)i]), token));
        Assert.That(await _storage.ListAsync(folder, CancellationToken.None), Has.Count.EqualTo(205));
    }

    private async Task<byte[]> ReadAsync(StorageKey key)
    {
        await using Stream stream = await _storage.OpenReadAsync(key, CancellationToken.None)
            ?? throw new AssertionException($"{key} is missing.");
        using MemoryStream copy = new();
        await stream.CopyToAsync(copy);
        return copy.ToArray();
    }
}
