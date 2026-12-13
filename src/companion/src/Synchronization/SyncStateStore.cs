using System.Data;

using ArtisanLogbook.HistoryStore;

using Dapper;

using Microsoft.Data.Sqlite;

namespace ArtisanLogbook.Synchronization;

internal sealed record LocalStream(
    Guid StreamId, Guid Namespace, Guid Database, bool Active, long PublishedRevision, long NextSequence,
    string? LastError);

internal sealed record PendingPublication(
    Guid StreamId, long Sequence, long FromRevision, long ThroughRevision,
    long PayloadLength, string PayloadSha256, byte[] Descriptor, string PayloadFile);

internal sealed record ConsumptionCursor(
    Guid RemoteStream, Guid RemoteDevice, Guid RemoteDatabase, long LastSequence, long LastThroughRevision);

/// <summary>
/// Durable C08 state in its own SQLite database beside other Companion application data. It is independent of the
/// remote transport and of C03, so checkpoints never enter canonical history and history never depends on them.
/// Every transition is a single SQLite transaction; callers hold <see cref="SynchronizationStateLock"/> for exclusive use.
/// </summary>
internal sealed class SyncStateStore : IDisposable
{
    public const string FileName = "synchronization.sqlite3";
    public const string OutboxFolderName = "sync-outbox";
    private const int ApplicationId = 0x414C5359; // "ALSY"
    private const int CurrentSchemaVersion = 1;
    private const int MaximumMessageLength = 512;

    private readonly SqliteConnection _connection;

    private SyncStateStore(string directory, SqliteConnection connection)
    {
        Directory = directory;
        _connection = connection;
    }

    public string Directory { get; }

    public string OutboxDirectory => Path.Combine(Directory, OutboxFolderName);

    public static string PathIn(string directory) => Path.Combine(Path.GetFullPath(directory), FileName);

    public static SyncStateStore Open(string directory, bool readOnly = false)
    {
        directory = Path.GetFullPath(directory);
        string path = Path.Combine(directory, FileName);
        if (readOnly)
        {
            if (!File.Exists(path))
                throw new FileNotFoundException("No synchronization state exists yet.", path);
        }
        else
        {
            System.IO.Directory.CreateDirectory(directory);
            if (!File.Exists(path) && !OperatingSystem.IsWindows())
            {
                try
                {
                    using FileStream _ = new(path, new FileStreamOptions
                    {
                        Mode = FileMode.CreateNew,
                        Access = FileAccess.Write,
                        UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
                    });
                }
                catch (IOException) when (File.Exists(path))
                {
                }
            }
        }

        SqliteConnection connection = new(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = false,
            DefaultTimeout = 5
        }.ToString());
        try
        {
            connection.Open();
            Initialize(connection, readOnly);
            return new SyncStateStore(directory, connection);
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static void Initialize(SqliteConnection connection, bool readOnly)
    {
        if (!string.Equals(connection.ExecuteScalar<string>("PRAGMA quick_check(1)"), "ok", StringComparison.Ordinal))
            throw new InvalidDataException("The synchronization state database failed its integrity check.");
        connection.Execute("PRAGMA foreign_keys = ON");
        // A committed outbox entry must survive power loss before its batch is published remotely.
        if (!readOnly)
            connection.Execute("PRAGMA synchronous = FULL");
        int applicationId = connection.ExecuteScalar<int>("PRAGMA application_id");
        int version = connection.ExecuteScalar<int>("PRAGMA user_version");
        long objects = connection.ExecuteScalar<long>("SELECT COUNT(*) FROM sqlite_schema");
        if (applicationId == ApplicationId && version == CurrentSchemaVersion)
            return;
        if (applicationId != 0 || version != 0 || objects != 0 || readOnly)
            throw new InvalidDataException(
                "The synchronization state file is not a supported Artisan Logbook synchronization database.");

        if (!string.Equals(connection.ExecuteScalar<string>("PRAGMA journal_mode = WAL"), "wal", StringComparison.OrdinalIgnoreCase))
            throw new IOException("The synchronization state database could not enable write-ahead logging.");
        using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
        connection.Execute($"""
            CREATE TABLE device (
                singleton INTEGER PRIMARY KEY CHECK (singleton = 1),
                device_id TEXT NOT NULL
            );
            CREATE TABLE storage_binding (
                location TEXT PRIMARY KEY,
                namespace_id TEXT NOT NULL
            );
            CREATE TABLE publication_stream (
                stream_id TEXT PRIMARY KEY,
                namespace_id TEXT NOT NULL,
                database_id TEXT NOT NULL,
                active INTEGER NOT NULL CHECK (active IN (0, 1)),
                published_revision INTEGER NOT NULL CHECK (published_revision >= 0),
                next_sequence INTEGER NOT NULL CHECK (next_sequence >= 1),
                retired_reason TEXT,
                last_error TEXT
            );
            CREATE UNIQUE INDEX publication_stream_active
                ON publication_stream (namespace_id, database_id) WHERE active = 1;
            CREATE TABLE pending_publication (
                stream_id TEXT PRIMARY KEY REFERENCES publication_stream (stream_id),
                sequence INTEGER NOT NULL CHECK (sequence >= 1),
                from_revision INTEGER NOT NULL,
                through_revision INTEGER NOT NULL,
                payload_length INTEGER NOT NULL,
                payload_sha256 TEXT NOT NULL,
                descriptor BLOB NOT NULL,
                payload_file TEXT NOT NULL
            );
            CREATE TABLE consumption_cursor (
                namespace_id TEXT NOT NULL,
                database_id TEXT NOT NULL,
                remote_stream_id TEXT NOT NULL,
                remote_device_id TEXT NOT NULL,
                remote_database_id TEXT NOT NULL,
                last_sequence INTEGER NOT NULL CHECK (last_sequence >= 1),
                last_through_revision INTEGER NOT NULL,
                PRIMARY KEY (namespace_id, database_id, remote_stream_id)
            );
            CREATE TABLE history_anchor (
                namespace_id TEXT NOT NULL,
                database_id TEXT NOT NULL,
                revision INTEGER NOT NULL CHECK (revision >= 0),
                token TEXT NOT NULL,
                PRIMARY KEY (namespace_id, database_id)
            );
            CREATE TABLE sync_issue (
                namespace_id TEXT NOT NULL,
                database_id TEXT NOT NULL,
                remote_stream_id TEXT NOT NULL,
                sequence INTEGER NOT NULL,
                kind TEXT NOT NULL,
                message TEXT NOT NULL,
                attempts INTEGER NOT NULL,
                PRIMARY KEY (namespace_id, database_id, remote_stream_id)
            );
            PRAGMA application_id = {ApplicationId};
            PRAGMA user_version = {CurrentSchemaVersion};
            """, transaction: transaction);
        transaction.Commit();
    }

    public Guid? ReadDevice() =>
        ToGuid(_connection.ExecuteScalar<string?>("SELECT device_id FROM device WHERE singleton = 1"));

    public Guid GetOrCreateDevice()
    {
        Guid? existing = ReadDevice();
        if (existing is Guid device)
            return device;
        Guid created = Guid.NewGuid();
        InTransaction(transaction => SetDevice(created, transaction));
        return created;
    }

    private void SetDevice(Guid device, IDbTransaction transaction) => _connection.Execute("""
        INSERT INTO device (singleton, device_id) VALUES (1, @Device)
        ON CONFLICT (singleton) DO UPDATE SET device_id = excluded.device_id
        """, new { Device = Text(device) }, transaction);

    /// <summary>A publisher's identity cannot change within a stream, including streams in other namespaces.</summary>
    public Guid RotateDeviceAndRetireStreams(string reason)
    {
        Guid device = Guid.NewGuid();
        InTransaction(transaction =>
        {
            _connection.Execute("""
                DELETE FROM pending_publication WHERE stream_id IN (SELECT stream_id FROM publication_stream WHERE active = 1);
                UPDATE publication_stream SET active = 0, retired_reason = @Reason WHERE active = 1;
                """, new { Reason = Truncate(reason) }, transaction);
            SetDevice(device, transaction);
        });
        return device;
    }

    public Guid? GetBinding(string location) => ToGuid(_connection.ExecuteScalar<string?>(
        "SELECT namespace_id FROM storage_binding WHERE location = @location", new { location }));

    public void SetBinding(string location, Guid namespaceId) => InTransaction(transaction => _connection.Execute("""
        INSERT INTO storage_binding (location, namespace_id) VALUES (@location, @Namespace)
        ON CONFLICT (location) DO UPDATE SET namespace_id = excluded.namespace_id
        """, new { location, Namespace = Text(namespaceId) }, transaction));

    public LocalStream? GetActiveStream(Guid namespaceId, Guid databaseId) =>
        QueryStreams("WHERE namespace_id = @Namespace AND database_id = @Database AND active = 1",
            new { Namespace = Text(namespaceId), Database = Text(databaseId) }).SingleOrDefault();

    public LocalStream GetStream(Guid streamId) =>
        QueryStreams("WHERE stream_id = @Stream", new { Stream = Text(streamId) }).Single();

    public IReadOnlyList<LocalStream> GetStreams(Guid namespaceId) =>
        QueryStreams("WHERE namespace_id = @Namespace", new { Namespace = Text(namespaceId) });

    public LocalStream CreateStream(Guid namespaceId, Guid databaseId)
    {
        Guid stream = Guid.NewGuid();
        InTransaction(transaction => _connection.Execute("""
            INSERT INTO publication_stream (stream_id, namespace_id, database_id, active, published_revision, next_sequence)
            VALUES (@Stream, @Namespace, @Database, 1, 0, 1)
            """, new { Stream = Text(stream), Namespace = Text(namespaceId), Database = Text(databaseId) }, transaction));
        return GetStream(stream);
    }

    /// <summary>
    /// Stops publishing to a stream. When the local database no longer contains what was published or consumed
    /// (restore), its consumption cursors are discarded as well so remote history is replayed into it.
    /// </summary>
    public PendingPublication? RetireStream(Guid streamId, string reason, bool resetConsumption)
    {
        LocalStream stream = GetStream(streamId);
        PendingPublication? pending = GetPendingForStream(streamId);
        InTransaction(transaction =>
        {
            _connection.Execute("""
                UPDATE publication_stream SET active = 0, retired_reason = @Reason WHERE stream_id = @Stream
                """, new { Stream = Text(streamId), Reason = Truncate(reason) }, transaction);
            _connection.Execute("DELETE FROM pending_publication WHERE stream_id = @Stream",
                new { Stream = Text(streamId) }, transaction);
            if (resetConsumption)
                ResetConsumption(stream.Namespace, stream.Database, transaction);
        });
        return pending;
    }

    /// <summary>Forgets what was consumed into a database that no longer contains it, so it is replayed.</summary>
    public void ResetConsumption(Guid namespaceId, Guid databaseId) =>
        InTransaction(transaction => ResetConsumption(namespaceId, databaseId, transaction));

    private void ResetConsumption(Guid namespaceId, Guid databaseId, IDbTransaction transaction)
    {
        object scope = new { Namespace = Text(namespaceId), Database = Text(databaseId) };
        foreach (string table in (string[])["consumption_cursor", "sync_issue", "history_anchor"])
            _connection.Execute($"DELETE FROM {table} WHERE namespace_id = @Namespace AND database_id = @Database",
                scope, transaction);
    }

    /// <summary>
    /// The latest C03 revision mark recorded together with a consumption or publication checkpoint of this database.
    /// Every checkpoint refers to history at or before it, so a database still containing it contains them all.
    /// </summary>
    public HistoryRevisionMark? GetAnchor(Guid namespaceId, Guid databaseId) =>
        _connection.Query<(long Revision, string Token)>("""
            SELECT revision, token FROM history_anchor WHERE namespace_id = @Namespace AND database_id = @Database
            """, new { Namespace = Text(namespaceId), Database = Text(databaseId) })
            .Select(row => new HistoryRevisionMark(row.Revision, Guid.Parse(row.Token)))
            .SingleOrDefault();

    private void SetAnchor(Guid namespaceId, Guid databaseId, HistoryRevisionMark anchor, IDbTransaction transaction)
    {
        int changed = _connection.Execute("""
            INSERT INTO history_anchor (namespace_id, database_id, revision, token)
            VALUES (@Namespace, @Database, @Revision, @Token)
            ON CONFLICT (namespace_id, database_id) DO UPDATE SET revision = excluded.revision, token = excluded.token
            WHERE excluded.revision >= history_anchor.revision
            """, new { Namespace = Text(namespaceId), Database = Text(databaseId), anchor.Revision, Token = Text(anchor.Token) },
            transaction);
        if (changed != 1)
            throw new InvalidOperationException("The local history revision moved backwards during synchronization.");
    }

    public void SetPublicationError(Guid streamId, string? message) => InTransaction(transaction => _connection.Execute(
        "UPDATE publication_stream SET last_error = @Message WHERE stream_id = @Stream",
        new { Stream = Text(streamId), Message = message is null ? null : Truncate(message) }, transaction));

    public IReadOnlyList<PendingPublication> GetPending(Guid namespaceId) =>
        QueryPending("WHERE s.namespace_id = @Namespace", new { Namespace = Text(namespaceId) });

    public PendingPublication? GetPendingForStream(Guid streamId) =>
        QueryPending("WHERE p.stream_id = @Stream", new { Stream = Text(streamId) }).SingleOrDefault();

    public IReadOnlyList<PendingPublication> GetAllPending() => QueryPending("", null);

    /// <summary>Records a prepared batch together with a revision mark at or after its range.</summary>
    public void AddPending(PendingPublication pending, HistoryRevisionMark anchor)
    {
        if (anchor.Revision < pending.ThroughRevision)
            throw new ArgumentException("The anchor precedes the prepared batch.", nameof(anchor));
        LocalStream stream = GetStream(pending.StreamId);
        InTransaction(transaction =>
        {
            _connection.Execute("""
                INSERT INTO pending_publication (stream_id, sequence, from_revision, through_revision,
                    payload_length, payload_sha256, descriptor, payload_file)
                VALUES (@Stream, @Sequence, @FromRevision, @ThroughRevision,
                    @PayloadLength, @PayloadSha256, @Descriptor, @PayloadFile)
                """, new
            {
                Stream = Text(pending.StreamId),
                pending.Sequence,
                pending.FromRevision,
                pending.ThroughRevision,
                pending.PayloadLength,
                pending.PayloadSha256,
                pending.Descriptor,
                pending.PayloadFile
            }, transaction);
            SetAnchor(stream.Namespace, stream.Database, anchor, transaction);
        });
    }

    /// <summary>Advances the publication checkpoint after the batch was durably published and verified.</summary>
    public void CompletePublication(PendingPublication pending) => InTransaction(transaction =>
    {
        int updated = _connection.Execute("""
            UPDATE publication_stream
            SET published_revision = @ThroughRevision, next_sequence = @Sequence + 1, last_error = NULL
            WHERE stream_id = @Stream AND next_sequence = @Sequence AND published_revision = @FromRevision
            """, new
        {
            Stream = Text(pending.StreamId),
            pending.Sequence,
            pending.FromRevision,
            pending.ThroughRevision
        }, transaction);
        if (updated != 1)
            throw new InvalidOperationException("The publication checkpoint does not match its pending batch.");
        _connection.Execute("DELETE FROM pending_publication WHERE stream_id = @Stream",
            new { Stream = Text(pending.StreamId) }, transaction);
    });

    public ConsumptionCursor? GetCursor(Guid namespaceId, Guid databaseId, Guid remoteStream) =>
        QueryCursors("WHERE namespace_id = @Namespace AND database_id = @Database AND remote_stream_id = @Remote",
            new { Namespace = Text(namespaceId), Database = Text(databaseId), Remote = Text(remoteStream) })
            .SingleOrDefault();

    public IReadOnlyList<ConsumptionCursor> GetCursors(Guid namespaceId, Guid databaseId) =>
        QueryCursors("WHERE namespace_id = @Namespace AND database_id = @Database",
            new { Namespace = Text(namespaceId), Database = Text(databaseId) });

    /// <summary>
    /// Marks a batch consumed after its canonical import committed, clearing that stream's issue. The anchor is a
    /// revision mark taken after the import, so it covers every canonical change the import made.
    /// </summary>
    public void AdvanceCursor(Guid namespaceId, Guid databaseId, BatchDescriptor batch, HistoryRevisionMark anchor) =>
        InTransaction(transaction =>
    {
        object scope = new
        {
            Namespace = Text(namespaceId),
            Database = Text(databaseId),
            Remote = Text(batch.Stream),
            Device = Text(batch.Device),
            RemoteDatabase = Text(batch.Database),
            batch.Sequence,
            batch.FromRevision,
            batch.ThroughRevision
        };
        int changed = batch.Sequence == 1
            ? _connection.Execute("""
                INSERT INTO consumption_cursor (namespace_id, database_id, remote_stream_id, remote_device_id,
                    remote_database_id, last_sequence, last_through_revision)
                VALUES (@Namespace, @Database, @Remote, @Device, @RemoteDatabase, @Sequence, @ThroughRevision)
                """, scope, transaction)
            : _connection.Execute("""
                UPDATE consumption_cursor SET last_sequence = @Sequence, last_through_revision = @ThroughRevision
                WHERE namespace_id = @Namespace AND database_id = @Database AND remote_stream_id = @Remote
                    AND last_sequence = @Sequence - 1 AND last_through_revision = @FromRevision
                """, scope, transaction);
        if (changed != 1)
            throw new InvalidOperationException("The consumption checkpoint does not precede the imported batch.");
        SetAnchor(namespaceId, databaseId, anchor, transaction);
        _connection.Execute("""
            DELETE FROM sync_issue
            WHERE namespace_id = @Namespace AND database_id = @Database AND remote_stream_id = @Remote
            """, scope, transaction);
    });

    public void RecordIssue(Guid namespaceId, Guid databaseId, Guid remoteStream, long sequence, string kind, string message) =>
        InTransaction(transaction => _connection.Execute("""
            INSERT INTO sync_issue (namespace_id, database_id, remote_stream_id, sequence, kind, message, attempts)
            VALUES (@Namespace, @Database, @Remote, @Sequence, @Kind, @Message, 1)
            ON CONFLICT (namespace_id, database_id, remote_stream_id) DO UPDATE SET
                attempts = CASE WHEN sequence = excluded.sequence AND kind = excluded.kind THEN attempts + 1 ELSE 1 END,
                sequence = excluded.sequence, kind = excluded.kind, message = excluded.message
            """, new
        {
            Namespace = Text(namespaceId),
            Database = Text(databaseId),
            Remote = Text(remoteStream),
            Sequence = sequence,
            Kind = kind,
            Message = Truncate(message)
        }, transaction));

    public void ClearIssue(Guid namespaceId, Guid databaseId, Guid remoteStream) => InTransaction(transaction =>
        _connection.Execute("""
            DELETE FROM sync_issue
            WHERE namespace_id = @Namespace AND database_id = @Database AND remote_stream_id = @Remote
            """, new { Namespace = Text(namespaceId), Database = Text(databaseId), Remote = Text(remoteStream) },
            transaction));

    public IReadOnlyList<SyncIssue> GetIssues(Guid? namespaceId = null, Guid? databaseId = null) =>
        _connection.Query<(string Namespace, string Database, string Remote, long Sequence, string Kind, string Message, long Attempts)>("""
            SELECT namespace_id, database_id, remote_stream_id, sequence, kind, message, attempts FROM sync_issue
            WHERE (@Namespace IS NULL OR namespace_id = @Namespace) AND (@Database IS NULL OR database_id = @Database)
            ORDER BY namespace_id, database_id, remote_stream_id
            """, new { Namespace = namespaceId is Guid n ? Text(n) : null, Database = databaseId is Guid d ? Text(d) : null })
            .Select(row => new SyncIssue(Guid.Parse(row.Remote), row.Sequence, row.Kind, row.Message, (int)row.Attempts))
            .ToArray();

    public SyncStatus ReadStatus()
    {
        Guid? device = ReadDevice();
        var bindings = _connection.Query<(string Location, string Namespace)>(
            "SELECT location, namespace_id FROM storage_binding ORDER BY location").ToArray();
        IReadOnlyList<LocalStream> streams = QueryStreams("", null);
        IReadOnlyList<PendingPublication> pending = GetAllPending();
        var cursors = _connection.Query<(string Namespace, string Database, string Remote, string Device, string RemoteDatabase, long Sequence, long Through)>("""
            SELECT namespace_id, database_id, remote_stream_id, remote_device_id, remote_database_id,
                last_sequence, last_through_revision
            FROM consumption_cursor ORDER BY namespace_id, database_id, remote_stream_id
            """).ToArray();
        var issues = _connection.Query<(string Namespace, string Database, string Remote, long Sequence, string Kind, string Message, long Attempts)>("""
            SELECT namespace_id, database_id, remote_stream_id, sequence, kind, message, attempts FROM sync_issue
            ORDER BY namespace_id, database_id, remote_stream_id
            """).ToArray();
        return new SyncStatus(
            device,
            bindings.Select(b => new SyncStorageBinding(b.Location, Guid.Parse(b.Namespace))).ToArray(),
            streams.Select(s => new SyncPublicationStatus(s.Namespace, s.Database, s.StreamId, s.Active,
                s.PublishedRevision, s.NextSequence - 1, pending.Any(p => p.StreamId == s.StreamId), s.LastError)).ToArray(),
            cursors.Select(c => new SyncConsumptionStatus(Guid.Parse(c.Namespace), Guid.Parse(c.Database),
                Guid.Parse(c.Remote), Guid.Parse(c.Device), Guid.Parse(c.RemoteDatabase), c.Sequence, c.Through)).ToArray(),
            issues.Select(i => new SyncIssueStatus(Guid.Parse(i.Namespace), Guid.Parse(i.Database),
                new SyncIssue(Guid.Parse(i.Remote), i.Sequence, i.Kind, i.Message, (int)i.Attempts))).ToArray());
    }

    public void Dispose() => _connection.Dispose();

    internal static string Truncate(string message) =>
        message.Length <= MaximumMessageLength ? message : string.Concat(message.AsSpan(0, MaximumMessageLength - 1), "…");

    private IReadOnlyList<LocalStream> QueryStreams(string where, object? parameters) =>
        _connection.Query<(string Stream, string Namespace, string Database, long Active, long Published, long Next, string? Error)>($"""
            SELECT stream_id, namespace_id, database_id, active, published_revision, next_sequence, last_error
            FROM publication_stream {where} ORDER BY namespace_id, database_id, active DESC, stream_id
            """, parameters)
            .Select(row => new LocalStream(Guid.Parse(row.Stream), Guid.Parse(row.Namespace), Guid.Parse(row.Database),
                row.Active == 1, row.Published, row.Next, row.Error))
            .ToArray();

    private IReadOnlyList<PendingPublication> QueryPending(string where, object? parameters) =>
        _connection.Query<(string Stream, long Sequence, long From, long Through, long Length, string Sha, byte[] Descriptor, string File)>($"""
            SELECT p.stream_id, p.sequence, p.from_revision, p.through_revision, p.payload_length, p.payload_sha256, p.descriptor, p.payload_file
            FROM pending_publication p JOIN publication_stream s USING (stream_id) {where}
            ORDER BY s.active, p.stream_id
            """, parameters)
            .Select(row => new PendingPublication(Guid.Parse(row.Stream), row.Sequence, row.From, row.Through,
                row.Length, row.Sha, row.Descriptor, row.File))
            .ToArray();

    private IReadOnlyList<ConsumptionCursor> QueryCursors(string where, object parameters) =>
        _connection.Query<(string Remote, string Device, string Database, long Sequence, long Through)>($"""
            SELECT remote_stream_id, remote_device_id, remote_database_id, last_sequence, last_through_revision
            FROM consumption_cursor {where}
            """, parameters)
            .Select(row => new ConsumptionCursor(Guid.Parse(row.Remote), Guid.Parse(row.Device),
                Guid.Parse(row.Database), row.Sequence, row.Through))
            .ToArray();

    private void InTransaction(Action<IDbTransaction> action)
    {
        using SqliteTransaction transaction = _connection.BeginTransaction(deferred: false);
        action(transaction);
        transaction.Commit();
    }

    private static string Text(Guid value) => value.ToString("D");

    private static Guid? ToGuid(string? value) => value is null ? null : Guid.Parse(value);
}
