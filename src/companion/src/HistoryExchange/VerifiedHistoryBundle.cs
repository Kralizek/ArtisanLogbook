using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;

using ArtisanLogbook.History;

using ICSharpCode.SharpZipLib.Checksum;

using static ArtisanLogbook.HistoryExchange.HistoryPayloadV1;

namespace ArtisanLogbook.HistoryExchange;

/// <summary>
/// Owns an immutable private copy of a verified archive. Replay one sequence at a time;
/// the same archive can be replayed without retaining the decoded history.
/// </summary>
public sealed class VerifiedHistoryBundle : IDisposable
{
    private readonly FileStream _staged;
    private readonly Dictionary<string, HistoryZipLayout.Entry> _entries;
    private readonly Dictionary<string, HistoryBundle.Dataset> _manifest;

    private VerifiedHistoryBundle(FileStream staged, Dictionary<string, HistoryZipLayout.Entry> entries,
        Dictionary<string, HistoryBundle.Dataset> manifest) =>
        (_staged, _entries, _manifest) = (staged, entries, manifest);

    public static VerifiedHistoryBundle Stage(Stream source, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        FileStreamOptions options = new()
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None,
            Options = FileOptions.DeleteOnClose
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        string path = Path.Combine(Path.GetTempPath(), $"alhistory-{Guid.NewGuid():N}.tmp");
        FileStream staged = new(path, options);
        try
        {
            if (!OperatingSystem.IsWindows())
                File.Delete(path);
            byte[] buffer = new byte[64 * 1024];
            int read;
            while ((read = source.Read(buffer)) != 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                staged.Write(buffer.AsSpan(0, read));
            }
            cancellationToken.ThrowIfCancellationRequested();
            Dictionary<string, HistoryZipLayout.Entry> entries = HistoryZipLayout.Read(staged);
            VerifiedHistoryBundle verified = new(staged, entries, HistoryBundle.ReadManifest(staged, entries));
            foreach (CraftDimensions _ in verified.ReadDimensions(cancellationToken)) { }
            foreach (CraftObservation _ in verified.ReadCrafts(cancellationToken)) { }
            cancellationToken.ThrowIfCancellationRequested();
            return verified;
        }
        catch
        {
            staged.Dispose();
            throw;
        }
    }

    public IEnumerable<CraftDimensions> ReadDimensions(CancellationToken cancellationToken = default)
    {
        CraftDimensions empty = CraftDimensions.Empty;
        return Dimensions<Character, string>(HistoryBundle.Characters, x => x.Game, x => x.Key,
                (x, g) => empty with { Characters = [new(g, new(x.Key), x.Name, x.ClassFile)] }, HistoryBundle.CompareText, cancellationToken)
            .Concat(Dimensions<Recipe, int>(HistoryBundle.Recipes, x => x.Game, x => x.Id,
                (x, g) => empty with { Recipes = [new(g, x.Id, x.Name, x.ProfessionId, x.ProfessionExpansionKey, x.MaxQuality)] },
                Comparer<int>.Default.Compare, cancellationToken))
            .Concat(Dimensions<Profession, int>(HistoryBundle.Professions, x => x.Game, x => x.Id,
                (x, g) => empty with { Professions = [new(g, x.Id, x.Name, x.ParentId)] }, Comparer<int>.Default.Compare, cancellationToken))
            .Concat(Dimensions<Item, int>(HistoryBundle.Items, x => x.Game, x => x.Id,
                (x, g) => empty with { Items = [new(g, x.Id, x.Name, x.Quality)] }, Comparer<int>.Default.Compare, cancellationToken))
            .Concat(Dimensions<Expansion, string>(HistoryBundle.Expansions, x => x.Game, x => x.Key,
                (x, g) => empty with { Expansions = [new(g, x.Key, x.Name)] }, HistoryBundle.CompareText, cancellationToken))
            .Concat(Dimensions<Slot, (int, RecipeReagentDataSlotType?, int)>(HistoryBundle.Slots, x => x.Game,
                x => (x.RecipeId, ReadSlotType(x.DataSlotType), x.DataSlotIndex),
                (x, _) => empty with { RecipeReagentSlots = [ToModel(x)] },
                Comparer<(int, RecipeReagentDataSlotType?, int)>.Default.Compare, cancellationToken));
    }

    private IEnumerable<CraftDimensions> Dimensions<T, TKey>(string name, Func<T, Game> game, Func<T, TKey> key,
        Func<T, GameContext, CraftDimensions> map, Comparison<TKey> compare, CancellationToken token) where T : class
    {
        using DatasetReader<T> rows = Open<T>(name, token);
        GameContext? priorGame = null;
        TKey priorKey = default!;
        while (rows.MoveNext())
        {
            T wire = rows.Current;
            var (context, identity, model) = rows.Convert(() =>
            {
                GameContext context = game(wire).ToModel();
                return (context, key(wire), map(wire, context));
            });
            if (priorGame is not null)
            {
                int order = HistoryBundle.CompareGame(priorGame, context);
                if (order > 0 || order == 0 && compare(priorKey, identity) >= 0)
                    throw rows.Error("Duplicate identity or out-of-order dimension key.");
            }
            priorGame = context;
            priorKey = identity;
            Validate(CraftHistoryValidator.Validate(new([], model)), rows);
            yield return model;
        }
    }

    public IEnumerable<CraftObservation> ReadCrafts(CancellationToken cancellationToken = default)
    {
        using DatasetReader<Craft> rows = Open<Craft>(HistoryBundle.Crafts, cancellationToken);
        using var reagents = OpenAssociations<Reagent, CraftReagent>(HistoryBundle.Reagents, r => r.ToModel(), cancellationToken);
        using var outputs = OpenAssociations<Output, CraftOutput>(HistoryBundle.Outputs, o => o.ToModel(), cancellationToken);
        using var callbacks = OpenAssociations<CallbackEvidence, CraftOutputEvidence>(HistoryBundle.Callbacks, e => e.ToModel(), cancellationToken);
        using var configurations = OpenAssociations<Configuration, CraftConfigurationEvidence>(
            HistoryBundle.Configurations, e => new(e.SourceId, e.LocalKey, e.Payload), cancellationToken);
        using var schematics = OpenAssociations<Schematic, CraftRecipeSchematicEvidence>(
            HistoryBundle.Schematics, e => new(e.SourceId, e.Payload), cancellationToken);
        CraftIdentity? previous = null;
        while (rows.MoveNext())
        {
            Craft row = rows.Current;
            CraftIdentity identity = rows.Convert(row.Identity.ToModel);
            if (previous is not null && HistoryBundle.CompareIdentity(previous, identity) >= 0)
                throw rows.Error($"Duplicate identity or out-of-order craft ({identity.ShortId}).");
            previous = identity;
            CraftObservation craft = rows.Convert(() => row.ToModel(identity,
                reagents.Take(identity, row.ReagentsObserved), outputs.Take(identity, row.OutputsObserved),
                callbacks.Take(identity, row.OutputEvidenceObserved), configurations.Take(identity, row.ConfigurationEvidenceObserved),
                schematics.Take(identity, row.SchematicEvidenceObserved)));
            Validate(HistoryValidator.Validate([craft]), rows);
            yield return craft;
        }
        reagents.Finish();
        outputs.Finish();
        callbacks.Finish();
        configurations.Finish();
        schematics.Finish();
    }

    private static void Validate<T>(IReadOnlyList<HistoryValidationError> errors, DatasetReader<T> rows) where T : class
    {
        if (errors.Count != 0)
        {
            HistoryValidationError error = errors[0];
            string craft = error.Identity is { } identity ? $"Craft {identity.ShortId} " : "";
            throw rows.Error($"{craft}{error.Field}: {error.Message}");
        }
    }

    private DatasetReader<T> Open<T>(string name, CancellationToken token) where T : class =>
        new(_staged, _entries[name], _manifest[name], token);

    private AssociationReader<TWire, TModel> OpenAssociations<TWire, TModel>(string name, Func<TWire, TModel> map,
        CancellationToken token) where TWire : class => new(Open<Association<TWire>>(name, token), map);

    private sealed class AssociationReader<TWire, TModel>(DatasetReader<Association<TWire>> rows, Func<TWire, TModel> map) : IDisposable
        where TWire : class
    {
        private CraftIdentity? _identity;
        private bool _initialized;

        private void Advance()
        {
            _initialized = true;
            CraftIdentity? next = rows.MoveNext() ? rows.Convert(rows.Current.Identity.ToModel) : null;
            if (next is not null && _identity is not null && HistoryBundle.CompareIdentity(next, _identity) < 0)
                throw rows.Error($"Out-of-order craft reference ({next.ShortId}).");
            _identity = next;
        }

        public IReadOnlyList<TModel>? Take(CraftIdentity parent, bool observed)
        {
            if (!_initialized) Advance();
            if (_identity is not null && HistoryBundle.CompareIdentity(_identity, parent) < 0)
                throw rows.Error($"Unknown craft reference ({_identity.ShortId}).");
            List<TModel>? values = null;
            while (parent == _identity)
            {
                if (!observed)
                    throw rows.Error($"Craft {parent.ShortId} has rows for an unobserved collection.");
                (values ??= []).Add(rows.Convert(() => map(rows.Current.Value)));
                Advance();
            }
            return observed ? values ?? [] : null;
        }

        public void Finish()
        {
            if (!_initialized) Advance();
            if (_identity is not null)
                throw rows.Error($"Unknown craft reference ({_identity.ShortId}).");
        }

        public void Dispose() => rows.Dispose();
    }

    private sealed class DatasetReader<T> : IDisposable where T : class
    {
        private readonly HistoryZipMember _member;
        private readonly uint _expectedCrc;
        private readonly HistoryBundle.Dataset _dataset;
        private readonly CancellationToken _token;
        private readonly byte[] _buffer = new byte[32 * 1024];
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private ArrayBufferWriter<byte>? _partial;
        private readonly Crc32 _crc = new();
        private long _bytes, _count;
        private int _offset, _available;

        public DatasetReader(Stream archive, HistoryZipLayout.Entry entry, HistoryBundle.Dataset dataset, CancellationToken token)
        {
            _member = new(archive, entry);
            _expectedCrc = entry.Crc;
            _dataset = dataset;
            _token = token;
        }

        public T Current { get; private set; } = null!;

        public bool MoveNext()
        {
            _token.ThrowIfCancellationRequested();
            while (true)
            {
                if (_offset == _available)
                {
                    _token.ThrowIfCancellationRequested();
                    _offset = 0;
                    _available = _member.Read(_buffer, 0, _buffer.Length);
                    if (_available == 0)
                    {
                        if (_partial is { WrittenCount: > 0 })
                            throw Error("Truncated NDJSON record (missing final LF).");
                        if (_bytes != _dataset.UncompressedLength || _count != _dataset.RecordCount ||
                            ConvertHash() != _dataset.Sha256 || _crc.Value != _expectedCrc)
                            throw Error("Record count, length, SHA-256 or ZIP CRC integrity check failed.");
                        return false;
                    }
                    _bytes += _available;
                    if (_bytes > _dataset.UncompressedLength)
                        throw Error("Uncompressed length exceeds the manifest.");
                    ReadOnlySpan<byte> block = _buffer.AsSpan(0, _available);
                    _hash.AppendData(block);
                    _crc.Update(new ArraySegment<byte>(_buffer, 0, _available));
                }

                ReadOnlySpan<byte> remaining = _buffer.AsSpan(_offset, _available - _offset);
                int newline = remaining.IndexOf((byte)'\n');
                ReadOnlySpan<byte> fragment = newline < 0 ? remaining : remaining[..newline];
                _offset += newline < 0 ? fragment.Length : fragment.Length + 1;
                if (newline < 0 || _partial is { WrittenCount: > 0 })
                {
                    _partial ??= new();
                    if (fragment.Length > HistoryBundle.MaximumRowBytes - _partial.WrittenCount)
                        throw Error("NDJSON record exceeds the 128 MiB record limit.");
                    _partial.Write(fragment);
                    if (newline < 0) continue;
                    fragment = _partial.WrittenSpan;
                }

                if (++_count > _dataset.RecordCount)
                    throw Error("Record count exceeds the manifest.");
                Current = HistoryBundle.Decode<T>(fragment, Location);
                _partial?.ResetWrittenCount();
                return true;
            }
        }

        private string Location => $"'{_dataset.Path}' (record {Math.Max(1, _count)})";
        private string ConvertHash() => System.Convert.ToHexStringLower(_hash.GetHashAndReset());
        public InvalidDataException Error(string message, Exception? inner = null) => new($"{Location}: {message}", inner);

        public TResult Convert<TResult>(Func<TResult> convert)
        {
            try { return convert(); }
            catch (Exception exception) when (exception is JsonException or ArgumentException)
            {
                throw Error(exception.Message, exception);
            }
        }

        public void Dispose() => _hash.Dispose();
    }

    public void Dispose() => _staged.Dispose();
}
