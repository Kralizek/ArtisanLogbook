using ArtisanLogbook.History;
using ArtisanLogbook.HistoryExchange;
using ArtisanLogbook.RemoteStorage;
using ArtisanLogbook.Synchronization;

using NUnit.Framework;

using Store = ArtisanLogbook.HistoryStore.HistoryStore;

namespace Tests.Synchronization;

internal static class Crafts
{
    public static readonly GameContext Retail = new(GameProject.Retail);
    public static readonly GameContext Forever = new(GameProject.Forever, "progression");

    public static CraftObservation Craft(string origin, string id, GameContext? game = null, int recipe = 7) =>
        new(new(origin, id), game ?? Retail, DateTimeOffset.Parse("2026-11-29T12:00:00Z"),
            recipe, new("character"));
}

/// <summary>One Companion installation: an isolated DuckDB history and synchronization state directory.</summary>
internal sealed class Device : IDisposable
{
    private Store? _store;

    public Device(string root, string name)
    {
        Root = Path.Combine(root, name);
        Directory.CreateDirectory(Root);
        _store = new Store(DatabasePath);
    }

    public string Root { get; }

    public string DatabasePath => Path.Combine(Root, "history.duckdb");

    public string StateDirectory => Path.Combine(Root, "synchronization");

    public Store History => _store ?? throw new InvalidOperationException("The device is stopped.");

    public SynchronizationOptions Options { get; set; } = new();

    public Func<string, CancellationToken, Task>? FaultPoint { get; set; }

    public long Revision => History.GetCurrentRevision();

    public SynchronizationService Service(ISyncStorage storage, string location) =>
        new(History, storage, location, StateDirectory, Options) { FaultPoint = FaultPoint };

    public Task<SyncSummary> SyncAsync(SharedDirectory shared, CancellationToken cancellationToken = default) =>
        Service(shared.Storage(), shared.Path).SynchronizeAsync(cancellationToken);

    public async Task<SyncSummary> SyncOkAsync(SharedDirectory shared)
    {
        SyncSummary summary = await SyncAsync(shared);
        Assert.That(summary.Outcome, Is.EqualTo(SyncOutcome.Completed), () => summary.Error ?? string.Join("; ", summary.Issues));
        return summary;
    }

    public SyncStatus Status => SynchronizationService.ReadStatus(StateDirectory);

    /// <summary>Simulates a complete application restart.</summary>
    public void Restart()
    {
        Stop();
        _store = new Store(DatabasePath);
    }

    public void Stop()
    {
        _store?.Dispose();
        _store = null;
    }

    public void Start() => _store ??= new Store(DatabasePath);

    public void Write(params CraftObservation[] crafts)
    {
        foreach (CraftObservation craft in crafts)
            Assert.That(History.Write(craft).IsSuccessful, Is.True, craft.Identity.ToString);
    }

    /// <summary>Canonical C15 bytes of the complete history; equal bytes mean equal canonical histories.</summary>
    public byte[] Canonical()
    {
        using MemoryStream stream = new();
        HistoryBundle.Write(stream, History.ReadHistory());
        return stream.ToArray();
    }

    public void Dispose() => Stop();
}

internal sealed class SharedDirectory(string path)
{
    public string Path { get; } = path;

    public Func<ISyncStorage, ISyncStorage>? Decorate { get; set; }

    public ISyncStorage Storage()
    {
        LocalDirectoryStorage storage = new(Path);
        return Decorate is null ? storage : Decorate(storage);
    }

    public string StreamsPath => System.IO.Path.Combine(Path, "streams");

    public IReadOnlyList<string> StreamFolders() =>
        Directory.Exists(StreamsPath) ? Directory.GetDirectories(StreamsPath).Order(StringComparer.Ordinal).ToArray() : [];

    public string StreamFolder(Guid stream) => System.IO.Path.Combine(StreamsPath, stream.ToString("N"));

    public IReadOnlyList<string> Descriptors(Guid stream) =>
        Directory.GetFiles(StreamFolder(stream), "*.json").Order(StringComparer.Ordinal).ToArray();

    public IReadOnlyList<string> Payloads(Guid stream) =>
        Directory.GetFiles(StreamFolder(stream), "*.alhistory").Order(StringComparer.Ordinal).ToArray();

    public string Payload(Guid stream, long sequence) => System.IO.Path.Combine(StreamFolder(stream), $"{sequence:D12}.alhistory");

    public string Descriptor(Guid stream, long sequence) => System.IO.Path.Combine(StreamFolder(stream), $"{sequence:D12}.json");

    public IReadOnlyList<string> AllFiles() =>
        Directory.Exists(Path) ? Directory.GetFiles(Path, "*", SearchOption.AllDirectories) : [];

    public static CraftHistory ReadPayload(string file)
    {
        using FileStream stream = File.OpenRead(file);
        using VerifiedHistoryBundle bundle = VerifiedHistoryBundle.Stage(stream);
        CraftDimensions[] dimensions = bundle.ReadDimensions(CancellationToken.None).ToArray();
        CraftObservation[] crafts = bundle.ReadCrafts(CancellationToken.None).ToArray();
        return new CraftHistory(crafts, dimensions.Length == 0 ? CraftDimensions.Empty : new CraftDimensions(
            [.. dimensions.SelectMany(d => d.Characters)], [.. dimensions.SelectMany(d => d.Recipes)],
            [.. dimensions.SelectMany(d => d.Professions)], [.. dimensions.SelectMany(d => d.Items)],
            [.. dimensions.SelectMany(d => d.Expansions)]));
    }
}

/// <summary>Injects transport failures in front of a real storage provider.</summary>
internal sealed class FaultyStorage(ISyncStorage inner) : ISyncStorage
{
    public Func<StorageKey, Exception?>? FailPublish { get; set; }

    public Func<StorageKey, Stream, Stream>? WrapPublishedContent { get; set; }

    public Func<Exception?>? FailList { get; set; }

    public Task<IReadOnlyList<StorageEntry>> ListAsync(StorageKey? folder, CancellationToken cancellationToken) =>
        FailList?.Invoke() is { } failure ? throw failure : inner.ListAsync(folder, cancellationToken);

    public Task<Stream?> OpenReadAsync(StorageKey key, CancellationToken cancellationToken) =>
        inner.OpenReadAsync(key, cancellationToken);

    public Task<PublishOutcome> PublishIfAbsentAsync(StorageKey key, Stream content, CancellationToken cancellationToken)
    {
        if (FailPublish?.Invoke(key) is { } failure)
            throw failure;
        return inner.PublishIfAbsentAsync(key, WrapPublishedContent?.Invoke(key, content) ?? content, cancellationToken);
    }
}

/// <summary>Delivers part of a stream and then fails, like a copy interrupted by a lost connection.</summary>
internal sealed class FailingAfterStream(Stream inner, long limit) : Stream
{
    private long _read;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => _read; set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (_read >= limit)
            throw new IOException("Simulated interrupted copy.");
        int read = inner.Read(buffer, offset, (int)Math.Min(count, limit - _read));
        _read += read;
        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_read >= limit)
            throw new IOException("Simulated interrupted copy.");
        int read = await inner.ReadAsync(buffer[..(int)Math.Min(buffer.Length, limit - _read)], cancellationToken);
        _read += read;
        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

internal sealed class SimulatedCrashException(string point) : Exception($"Simulated crash at {point}.");
