using System.Security.Cryptography;

using ArtisanLogbook.History;
using ArtisanLogbook.HistoryExchange;
using ArtisanLogbook.HistoryStore;
using ArtisanLogbook.ImportService;
using ArtisanLogbook.RemoteStorage;

using HistoryStoreClient = ArtisanLogbook.HistoryStore.HistoryStore;

namespace ArtisanLogbook.Synchronization;

/// <summary>
/// C08: synchronizes one local C03 history through an <see cref="ISyncStorage"/> location by publishing this
/// database's journal as immutable C15 batches and importing other publishers' batches through C07. It never merges
/// data itself; C02 reconciliation inside the import decides every canonical change.
/// </summary>
public sealed class SynchronizationService
{
    private readonly HistoryStoreClient _history;
    private readonly ISyncStorage _storage;
    private readonly string _location;
    private readonly string _stateDirectory;
    private readonly SynchronizationOptions _options;

    /// <param name="history">The writable local history.</param>
    /// <param name="storage">The shared storage location.</param>
    /// <param name="storageLocation">A stable local description of the location, used to detect a missing marker.</param>
    /// <param name="stateDirectory">The directory of this installation's synchronization state.</param>
    /// <param name="options">Batch sizing and initialization options.</param>
    public SynchronizationService(HistoryStoreClient history, ISyncStorage storage, string storageLocation,
        string stateDirectory, SynchronizationOptions? options = null)
    {
        _history = history ?? throw new ArgumentNullException(nameof(history));
        _storage = storage ?? throw new ArgumentNullException(nameof(storage));
        ArgumentException.ThrowIfNullOrWhiteSpace(storageLocation);
        ArgumentException.ThrowIfNullOrWhiteSpace(stateDirectory);
        _location = storageLocation;
        _stateDirectory = Path.GetFullPath(stateDirectory);
        _options = options ?? new();
        if (_options.TargetBatchBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "The target batch size must be positive.");
        if (_options.MaxChangesPerBatch is < 1 or > HistoryStoreClient.MaximumChangePageSize)
            throw new ArgumentOutOfRangeException(nameof(options),
                $"Batches contain 1 to {HistoryStoreClient.MaximumChangePageSize} changes.");
    }

    // Test hook at crash-relevant boundaries; throwing simulates a process failure at that point.
    internal Func<string, CancellationToken, Task>? FaultPoint { get; init; }

    /// <summary>Reads durable synchronization state without touching history or storage.</summary>
    public static SyncStatus ReadStatus(string stateDirectory)
    {
        if (!File.Exists(SyncStateStore.PathIn(stateDirectory)))
            return new SyncStatus(null, [], [], [], []);
        using SyncStateStore state = SyncStateStore.Open(stateDirectory, readOnly: true);
        return state.ReadStatus();
    }

    /// <summary>
    /// Runs one synchronization cycle: import eligible remote batches, then publish outstanding local changes
    /// (including what was learned during the import). Throws <see cref="SynchronizationBusyException"/> when another
    /// cycle holds this installation's state and <see cref="OperationCanceledException"/> on cancellation; durable
    /// progress made before either remains valid.
    /// </summary>
    public async Task<SyncSummary> SynchronizeAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SyncStateLock _ = SyncStateLock.Acquire(_stateDirectory);
        using SyncStateStore state = SyncStateStore.Open(_stateDirectory);
        return await new Cycle(this, state, cancellationToken).RunAsync().ConfigureAwait(false);
    }

    private enum PublishResult
    {
        Published,
        Fork,
        Lost
    }

    private enum ImportResult
    {
        Imported,
        Stopped
    }

    private sealed class Cycle(SynchronizationService owner, SyncStateStore state, CancellationToken token)
    {
        private const int MaximumForksPerCycle = 2;
        private readonly HistoryStoreClient _history = owner._history;
        private readonly ISyncStorage _storage = owner._storage;
        private readonly SynchronizationOptions _options = owner._options;
        private readonly List<string> _warnings = [];
        private Guid _device;
        private Guid _database;
        private Guid _namespace;
        private LocalStream _stream = null!;
        private int _forks;
        private int _publishedBatches;
        private long _publishedChanges;
        private int _oversized;
        private int _importedBatches;
        private long _importedChanges;
        private long _insertedCrafts;
        private long _enrichedCrafts;
        private long _alreadyPresentCrafts;
        private long _insertedDimensions;
        private long _enrichedDimensions;
        private int _rejected;
        private int _conflicts;
        private int _gaps;
        private int _incomplete;

        public async Task<SyncSummary> RunAsync()
        {
            _device = state.GetOrCreateDevice();
            _database = _history.GetDatabaseId(token);
            long localRevision = _history.GetCurrentRevision(token);
            CleanOutbox();
            try
            {
                _namespace = await ResolveNamespaceAsync().ConfigureAwait(false);
            }
            catch (StorageUnavailableException exception)
            {
                return Summary(SyncOutcome.StorageUnavailable, exception.Message, localRevision);
            }

            _stream = ResolveStream();
            string? error = null;
            try
            {
                await ConsumeAsync().ConfigureAwait(false);
                await PublishAsync().ConfigureAwait(false);
            }
            catch (StorageUnavailableException exception)
            {
                error = exception.Message;
                state.SetPublicationError(_stream.StreamId, error);
            }
            IReadOnlyList<SyncIssue> issues = state.GetIssues(_namespace, _database);
            SyncOutcome outcome = error is not null ? SyncOutcome.StorageUnavailable
                : issues.Count > 0 ? SyncOutcome.CompletedWithIssues
                : SyncOutcome.Completed;
            return Summary(outcome, error, _history.GetCurrentRevision(token));
        }

        private SyncSummary Summary(SyncOutcome outcome, string? error, long localRevision)
        {
            bool resolved = _namespace != Guid.Empty;
            LocalStream? stream = resolved ? state.GetActiveStream(_namespace, _database) : null;
            return new SyncSummary
            {
                Outcome = outcome,
                Error = error,
                DeviceId = state.ReadDevice() ?? _device,
                NamespaceId = _namespace,
                DatabaseId = _database,
                StreamId = stream?.StreamId ?? Guid.Empty,
                PublishedBatches = _publishedBatches,
                PublishedChanges = _publishedChanges,
                OversizedBatches = _oversized,
                ImportedBatches = _importedBatches,
                ImportedCanonicalChanges = _importedChanges,
                InsertedCrafts = _insertedCrafts,
                EnrichedCrafts = _enrichedCrafts,
                AlreadyPresentCrafts = _alreadyPresentCrafts,
                InsertedDimensions = _insertedDimensions,
                EnrichedDimensions = _enrichedDimensions,
                RejectedBatches = _rejected,
                ConflictBatches = _conflicts,
                Gaps = _gaps,
                IncompleteRemoteBatches = _incomplete,
                PendingPublications = resolved ? state.GetPending(_namespace).Count : state.GetAllPending().Count,
                PublishedRevision = stream?.PublishedRevision ?? 0,
                LocalRevision = localRevision,
                Cursors = resolved
                    ? state.GetCursors(_namespace, _database)
                        .Select(c => new SyncCursorSummary(c.RemoteStream, c.RemoteDevice, c.LastSequence, c.LastThroughRevision))
                        .OrderBy(c => c.RemoteStream.ToString("N"), StringComparer.Ordinal).ToArray()
                    : [],
                Issues = resolved ? state.GetIssues(_namespace, _database) : [],
                Warnings = [.. _warnings]
            };
        }

        // ---- Identity -------------------------------------------------------------------------------------------

        private async Task<Guid> ResolveNamespaceAsync()
        {
            Guid? bound = state.GetBinding(owner._location);
            Guid? existing = await ReadMarkerAsync().ConfigureAwait(false);
            if (existing is null)
            {
                if (bound is not null && !_options.ReinitializeStorage)
                    throw new StorageUnavailableException(
                        "The synchronization directory was used before but its namespace marker is missing; it may be " +
                        "unmounted or still syncing. Retry later, or reinitialize it explicitly if it was reset.");
                using MemoryStream marker = new(SyncProtocol.EncodeMarker(Guid.NewGuid()));
                await _storage.PublishIfAbsentAsync(SyncProtocol.MarkerKey, marker, token).ConfigureAwait(false);
                existing = await ReadMarkerAsync().ConfigureAwait(false)
                    ?? throw new StorageUnavailableException("The synchronization namespace marker could not be read back.");
            }
            if (bound is not null && bound != existing)
                _warnings.Add("The synchronization directory belongs to a different namespace than before; " +
                    "its streams are tracked separately.");
            if (bound != existing)
                state.SetBinding(owner._location, existing.Value);
            return existing.Value;
        }

        private async Task<Guid?> ReadMarkerAsync()
        {
            byte[]? bytes = await ReadMetadataAsync(SyncProtocol.MarkerKey).ConfigureAwait(false);
            return bytes is null ? null : SyncProtocol.DecodeMarker(bytes);
        }

        /// <summary>
        /// Selects this database's publication stream. Every publication and consumption checkpoint is recorded
        /// together with a C03 revision mark taken at or after the history it refers to. A database that no longer
        /// contains that random mark was restored or rolled back, even if it has since reached the same revision
        /// with the same journal entries: its stream and consumption cursors are retired, it is published again as
        /// a new stream from revision zero and remote batches are replayed into it.
        /// </summary>
        private LocalStream ResolveStream()
        {
            LocalStream? active = state.GetActiveStream(_namespace, _database);
            HistoryRevisionMark? anchor = state.GetAnchor(_namespace, _database);
            if (anchor is null || _history.ContainsRevisionMark(anchor, token))
                return active ?? state.CreateStream(_namespace, _database);
            _warnings.Add("The local history no longer contains what this installation published from or imported " +
                "into it (it was restored or rolled back). It is published again as a new stream and remote batches " +
                "are replayed into it.");
            if (active is not null)
            {
                PendingPublication? pending = state.RetireStream(active.StreamId,
                    "Local history was restored or rolled back.", resetConsumption: true);
                if (pending is not null)
                    TryDelete(Path.Combine(state.OutboxDirectory, pending.PayloadFile));
            }
            else
                state.ResetConsumption(_namespace, _database);
            return state.CreateStream(_namespace, _database);
        }

        // ---- Consumption ----------------------------------------------------------------------------------------

        private async Task ConsumeAsync()
        {
            IReadOnlyList<StorageEntry> entries = await _storage.ListAsync(SyncProtocol.StreamsFolder, token).ConfigureAwait(false);
            // Listing order carries no meaning; sort only for deterministic diagnostics.
            List<Guid> streams = entries
                .Where(e => e.IsFolder)
                .Select(e => SyncProtocol.TryParseStreamFolder(e.Name, out Guid stream) ? stream : Guid.Empty)
                .Where(s => s != Guid.Empty && s != _stream.StreamId)
                .OrderBy(s => s.ToString("N"), StringComparer.Ordinal)
                .ToList();
            CompanionImportService import = new(_history);
            foreach (Guid stream in streams)
            {
                token.ThrowIfCancellationRequested();
                await ConsumeStreamAsync(stream, import).ConfigureAwait(false);
            }
        }

        private async Task ConsumeStreamAsync(Guid remote, CompanionImportService import)
        {
            ConsumptionCursor? cursor = state.GetCursor(_namespace, _database, remote);
            long lastSequence = cursor?.LastSequence ?? 0;
            long lastThrough = cursor?.LastThroughRevision ?? 0;
            Guid? device = cursor?.RemoteDevice;
            Guid? database = cursor?.RemoteDatabase;

            IReadOnlyList<StorageEntry> entries = await _storage.ListAsync(SyncProtocol.StreamFolder(remote), token)
                .ConfigureAwait(false);
            Dictionary<long, StorageEntry> descriptors = [];
            foreach (StorageEntry entry in entries)
            {
                if (!entry.IsFolder && SyncProtocol.TryParseDescriptorName(entry.Name, out long sequence) && sequence > lastSequence)
                    descriptors[sequence] = entry;
            }
            if (descriptors.Count == 0)
            {
                state.ClearIssue(_namespace, _database, remote);
                return;
            }

            long expected = lastSequence + 1;
            foreach (long sequence in descriptors.Keys.Order())
            {
                token.ThrowIfCancellationRequested();
                if (sequence != expected)
                {
                    Stop(remote, expected, SyncIssueKinds.Gap,
                        $"Batch {expected} is missing while batch {sequence} exists; later batches wait for it.");
                    _gaps++;
                    return;
                }

                BatchDescriptor descriptor;
                try
                {
                    byte[] bytes = await ReadMetadataAsync(SyncProtocol.DescriptorKey(remote, sequence)).ConfigureAwait(false)
                        ?? throw new InvalidDataException("The batch descriptor disappeared while it was being read.");
                    descriptor = SyncProtocol.DecodeDescriptor(bytes);
                    if (descriptor.Stream != remote || descriptor.Sequence != sequence)
                        throw new InvalidDataException("The batch descriptor does not match its location.");
                    if (descriptor.Namespace != _namespace)
                        throw new InvalidDataException("The batch belongs to a different synchronization namespace.");
                    if (descriptor.FromRevision != lastThrough)
                        throw new InvalidDataException(
                            $"The batch starts after revision {descriptor.FromRevision}, but the stream was consumed through {lastThrough}.");
                    if ((device is not null && device != descriptor.Device) || (database is not null && database != descriptor.Database))
                        throw new InvalidDataException("The batch publisher differs from earlier batches of its stream.");
                }
                catch (InvalidDataException exception)
                {
                    Stop(remote, sequence, SyncIssueKinds.Invalid, $"Batch {sequence} metadata was rejected: {exception.Message}");
                    _rejected++;
                    return;
                }

                StorageEntry? payload = entries.FirstOrDefault(e => !e.IsFolder && SyncProtocol.IsPayloadName(e.Name, sequence));
                if (payload is null)
                {
                    Stop(remote, sequence, SyncIssueKinds.Incomplete,
                        $"Batch {sequence} from device {descriptor.Device} has no payload yet.");
                    _incomplete++;
                    return;
                }
                if (payload.Length != descriptor.PayloadLength)
                {
                    Stop(remote, sequence, SyncIssueKinds.Invalid,
                        $"Batch {sequence} from device {descriptor.Device} has a payload of unexpected length.");
                    _rejected++;
                    return;
                }

                if (await ImportAsync(descriptor, import).ConfigureAwait(false) != ImportResult.Imported)
                    return;
                if (owner.FaultPoint is { } fault)
                    await fault("consume:after-import", token).ConfigureAwait(false);
                state.AdvanceCursor(_namespace, _database, descriptor, _history.MarkCurrentRevision(token));
                lastThrough = descriptor.ThroughRevision;
                device = descriptor.Device;
                database = descriptor.Database;
                expected++;
            }
        }

        private async Task<ImportResult> ImportAsync(BatchDescriptor descriptor, CompanionImportService import)
        {
            string batch = $"Batch {descriptor.Sequence} from device {descriptor.Device}";
            Stream raw = await _storage.OpenReadAsync(SyncProtocol.PayloadKey(descriptor.Stream, descriptor.Sequence), token)
                .ConfigureAwait(false)
                ?? throw new StorageUnavailableException("A listed batch payload disappeared while it was being read.");
            VerifiedHistoryBundle bundle;
            using (VerifyingReadStream verifying = new(raw, descriptor.PayloadLength))
            {
                try
                {
                    bundle = VerifiedHistoryBundle.Stage(verifying, token);
                    try
                    {
                        await verifying.VerifyAsync(descriptor.PayloadSha256, token).ConfigureAwait(false);
                    }
                    catch
                    {
                        bundle.Dispose();
                        throw;
                    }
                }
                catch (InvalidDataException exception)
                {
                    Stop(descriptor.Stream, descriptor.Sequence, SyncIssueKinds.Invalid, $"{batch} was rejected: {exception.Message}");
                    _rejected++;
                    return ImportResult.Stopped;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                    && exception is not StorageUnavailableException)
                {
                    throw new StorageUnavailableException($"{batch} could not be read: {exception.GetType().Name}.", exception);
                }
            }

            using (bundle)
            {
                long before = _history.GetCurrentRevision(token);
                StagedHistoryWriteResult result;
                try
                {
                    result = import.ImportStagedHistory(bundle.ReadDimensions(token), bundle.ReadCrafts(token), token);
                }
                catch (InvalidDataException exception)
                {
                    Stop(descriptor.Stream, descriptor.Sequence, SyncIssueKinds.Invalid, $"{batch} was rejected: {exception.Message}");
                    _rejected++;
                    return ImportResult.Stopped;
                }
                if (!result.IsSuccessful)
                {
                    bool conflict = result.ValidationErrors.Count == 0;
                    Stop(descriptor.Stream, descriptor.Sequence, conflict ? SyncIssueKinds.Conflict : SyncIssueKinds.Invalid,
                        $"{batch} was not imported: {Describe(result)}");
                    if (conflict) _conflicts++;
                    else _rejected++;
                    return ImportResult.Stopped;
                }
                _importedBatches++;
                _importedChanges += _history.GetCurrentRevision(token) - before;
                _insertedCrafts += result.InsertedCrafts;
                _enrichedCrafts += result.EnrichedCrafts;
                _alreadyPresentCrafts += result.AlreadyPresentCrafts;
                _insertedDimensions += result.InsertedDimensions;
                _enrichedDimensions += result.EnrichedDimensions;
                return ImportResult.Imported;
            }
        }

        private static string Describe(StagedHistoryWriteResult result)
        {
            if (result.ValidationErrors.FirstOrDefault() is { } error)
                return $"validation failed for craft {Identity(error.Identity)} field {error.Field}: {error.Message}";
            if (result.CraftConflicts.FirstOrDefault() is { } conflict)
                return $"craft {Identity(conflict.Identity)} conflicts on {conflict.Field}: {conflict.Description}";
            DimensionConflict dimension = result.DimensionConflicts[0];
            return $"{dimension.Dimension} {dimension.Key} conflicts: {dimension.Message}";

            static string Identity(CraftIdentity? identity) =>
                identity is null ? "(unidentified)" : $"{identity.Origin}/{identity.Observation}";
        }

        private void Stop(Guid remote, long sequence, string kind, string message) =>
            state.RecordIssue(_namespace, _database, remote, sequence, kind, message);

        // ---- Publication ----------------------------------------------------------------------------------------

        private async Task PublishAsync()
        {
            // Fix the window first: changes committed while publishing get later revisions and wait for the next cycle.
            long upper = _history.GetCurrentRevision(token);
            await FlushPendingAsync().ConfigureAwait(false);

            int pageSize = _options.MaxChangesPerBatch;
            while (true)
            {
                _stream = state.GetStream(_stream.StreamId);
                long after = _stream.PublishedRevision;
                if (after >= upper)
                    return;
                token.ThrowIfCancellationRequested();
                if (owner.FaultPoint is { } fault)
                    await fault("publish:before-page", token).ConfigureAwait(false);

                HistoryChangePage page = _history.ReadChangesSince(after, pageSize, token, upper);
                long through = page.NextRevision;
                if (page.Changes.Count == 0 || through - after != page.Changes.Count || page.Changes[^1].Revision != through)
                    throw new InvalidOperationException("The history change journal is not contiguous; publication stopped.");

                Directory.CreateDirectory(state.OutboxDirectory);
                string temporary = Path.Combine(state.OutboxDirectory, $".prep-{Guid.NewGuid():N}");
                long length;
                string sha;
                try
                {
                    (length, sha) = WritePayload(temporary, page.History);
                    if (length > _options.TargetBatchBytes && page.Changes.Count > 1)
                    {
                        // Fewer journal entries, same fixed window; a canonical record is never split.
                        pageSize = Math.Max(1, page.Changes.Count / 2);
                        continue;
                    }
                    long sequence = _stream.NextSequence;
                    string file = $"{_stream.StreamId:N}-{sequence:D12}.alhistory";
                    File.Move(temporary, Path.Combine(state.OutboxDirectory, file), overwrite: true);
                    byte[] descriptor = SyncProtocol.EncodeDescriptor(new BatchDescriptor(
                        _namespace, _device, _database, _stream.StreamId, sequence, after, through, length, sha));
                    PendingPublication pending = new(_stream.StreamId, sequence, after, through,
                        length, sha, descriptor, file);
                    state.AddPending(pending, _history.MarkCurrentRevision(token));
                    if (length > _options.TargetBatchBytes)
                        _oversized++;
                }
                finally
                {
                    File.Delete(temporary);
                }

                if (owner.FaultPoint is { } afterOutbox)
                    await afterOutbox("publish:after-outbox", token).ConfigureAwait(false);
                if (!await FlushPendingAsync().ConfigureAwait(false))
                    pageSize = _options.MaxChangesPerBatch;
                else if (length <= _options.TargetBatchBytes / 2)
                    pageSize = Math.Min(_options.MaxChangesPerBatch, pageSize * 2);
            }
        }

        private static (long Length, string Sha256) WritePayload(string path, CraftHistory history)
        {
            FileStreamOptions options = new() { Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using FileStream file = new(path, options);
            HistoryBundle.Write(file, history);
            file.Flush(flushToDisk: true);
            file.Position = 0;
            return (file.Length, Convert.ToHexStringLower(SHA256.HashData(file)));
        }

        /// <summary>Completes every pending publication; returns false if the active stream forked.</summary>
        private async Task<bool> FlushPendingAsync()
        {
            bool continued = true;
            foreach (PendingPublication pending in state.GetPendingForStream(_stream.StreamId))
            {
                token.ThrowIfCancellationRequested();
                string file = Path.Combine(state.OutboxDirectory, pending.PayloadFile);
                switch (await PublishPendingAsync(pending, file).ConfigureAwait(false))
                {
                    case PublishResult.Published:
                        state.CompletePublication(pending);
                        TryDelete(file);
                        _publishedBatches++;
                        _publishedChanges += pending.ThroughRevision - pending.FromRevision;
                        break;
                    case PublishResult.Lost:
                        // Nothing exists remotely for this sequence, so the range is safely prepared again.
                        state.DropPending(pending.StreamId);
                        break;
                    case PublishResult.Fork:
                        state.DropPending(pending.StreamId);
                        TryDelete(file);
                        if (pending.StreamId == _stream.StreamId)
                        {
                            HandleFork();
                            continued = false;
                        }
                        break;
                }
            }
            return continued;
        }

        /// <summary>
        /// Another publisher already wrote different bytes for this stream sequence: the installation and its state
        /// were cloned. This copy abandons the shared stream, takes a new device identity and republishes its
        /// database from revision zero in a new stream. The other copy's batches remain valid and are consumed.
        /// </summary>
        private void HandleFork()
        {
            if (++_forks > MaximumForksPerCycle)
                throw new InvalidOperationException("Publication forked repeatedly; synchronization stopped.");
            PendingPublication? pending = state.RetireStream(_stream.StreamId,
                "Another installation published to this stream (cloned state).", resetConsumption: false);
            if (pending is not null)
                TryDelete(Path.Combine(state.OutboxDirectory, pending.PayloadFile));
            _device = Guid.NewGuid();
            state.ReplaceDevice(_device);
            _stream = state.CreateStream(_namespace, _database);
            _warnings.Add("Another installation published different batches under this installation's stream " +
                "(cloned synchronization state). This installation took a new device identity and republishes its history.");
        }

        private async Task<PublishResult> PublishPendingAsync(PendingPublication pending, string file)
        {
            StorageKey payloadKey = SyncProtocol.PayloadKey(pending.StreamId, pending.Sequence);
            StorageKey descriptorKey = SyncProtocol.DescriptorKey(pending.StreamId, pending.Sequence);
            if (!File.Exists(file))
            {
                byte[]? published = await ReadMetadataAsync(descriptorKey).ConfigureAwait(false);
                if (published is not null)
                {
                    if (!published.AsSpan().SequenceEqual(pending.Descriptor))
                        return PublishResult.Fork;
                    if (!await RemotePayloadMatchesAsync(payloadKey, pending).ConfigureAwait(false))
                        throw new StorageUnavailableException(
                            "A pending batch descriptor exists remotely, but its payload is missing or fails integrity verification; " +
                            "the publication checkpoint was not advanced.");
                    return PublishResult.Published;
                }
                if (!await RemotePayloadExistsAsync(payloadKey).ConfigureAwait(false))
                    return PublishResult.Lost;
                if (!await RemotePayloadMatchesAsync(payloadKey, pending).ConfigureAwait(false))
                    return PublishResult.Fork;
            }
            else
            {
                PublishOutcome outcome;
                await using (FileStream payload = new(file, FileMode.Open, FileAccess.Read, FileShare.Read))
                    outcome = await _storage.PublishIfAbsentAsync(payloadKey, payload, token).ConfigureAwait(false);
                if (outcome == PublishOutcome.AlreadyExists && !await RemotePayloadMatchesAsync(payloadKey, pending).ConfigureAwait(false))
                    return PublishResult.Fork;
            }
            if (owner.FaultPoint is { } afterPayload)
                await afterPayload("publish:after-payload", token).ConfigureAwait(false);

            using (MemoryStream descriptor = new(pending.Descriptor, writable: false))
            {
                if (await _storage.PublishIfAbsentAsync(descriptorKey, descriptor, token).ConfigureAwait(false) == PublishOutcome.AlreadyExists)
                {
                    byte[]? published = await ReadMetadataAsync(descriptorKey).ConfigureAwait(false);
                    if (published is null || !published.AsSpan().SequenceEqual(pending.Descriptor))
                        return PublishResult.Fork;
                }
            }
            if (owner.FaultPoint is { } afterDescriptor)
                await afterDescriptor("publish:after-descriptor", token).ConfigureAwait(false);
            return PublishResult.Published;
        }

        private async Task<bool> RemotePayloadExistsAsync(StorageKey key)
        {
            await using Stream? stream = await _storage.OpenReadAsync(key, token).ConfigureAwait(false);
            return stream is not null;
        }

        private async Task<bool> RemotePayloadMatchesAsync(StorageKey key, PendingPublication pending)
        {
            await using Stream? stream = await _storage.OpenReadAsync(key, token).ConfigureAwait(false);
            if (stream is null)
                return false;
            try
            {
                await using VerifyingReadStream verifying = new(stream, pending.PayloadLength);
                await verifying.VerifyAsync(pending.PayloadSha256, token).ConfigureAwait(false);
                return true;
            }
            catch (InvalidDataException)
            {
                return false;
            }
        }

        // ---- Helpers --------------------------------------------------------------------------------------------

        private async Task<byte[]?> ReadMetadataAsync(StorageKey key)
        {
            Stream? stream = await _storage.OpenReadAsync(key, token).ConfigureAwait(false);
            if (stream is null)
                return null;
            await using (stream)
            {
                byte[] buffer = new byte[SyncProtocol.MaximumMetadataBytes + 1];
                int total = 0;
                try
                {
                    int read;
                    while (total < buffer.Length
                        && (read = await stream.ReadAsync(buffer.AsMemory(total), token).ConfigureAwait(false)) > 0)
                        total += read;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                    && exception is not StorageUnavailableException)
                {
                    throw new StorageUnavailableException("Synchronization metadata could not be read.", exception);
                }
                if (total > SyncProtocol.MaximumMetadataBytes)
                    throw new InvalidDataException("Synchronization metadata exceeds its size limit.");
                return buffer[..total];
            }
        }

        private void CleanOutbox()
        {
            if (!Directory.Exists(state.OutboxDirectory))
                return;
            HashSet<string> referenced = state.GetAllPending().Select(p => p.PayloadFile).ToHashSet(StringComparer.Ordinal);
            foreach (string path in Directory.EnumerateFiles(state.OutboxDirectory))
            {
                if (!referenced.Contains(Path.GetFileName(path)))
                    TryDelete(path);
            }
        }

        private static void TryDelete(string path)
        {
            try
            {
                File.Delete(path);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
