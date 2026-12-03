using System.Buffers;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

using ArtisanLogbook.History;

using ICSharpCode.SharpZipLib.Checksum;

using static ArtisanLogbook.HistoryExchange.HistoryPayloadV1;

namespace ArtisanLogbook.HistoryExchange;

/// <summary>Portable v1 archive codec; does not open or modify authoritative history.</summary>
public static class HistoryBundle
{
    internal const int Version = 1;
    internal const int MaximumRowBytes = 128 * 1024 * 1024;
    internal const string Format = "ArtisanLogbookHistory";
    internal const string ManifestPath = "manifest.json";
    internal const string Characters = "dimensions/characters.ndjson";
    internal const string Recipes = "dimensions/recipes.ndjson";
    internal const string Professions = "dimensions/professions.ndjson";
    internal const string Items = "dimensions/items.ndjson";
    internal const string Expansions = "dimensions/expansions.ndjson";
    internal const string Slots = "dimensions/reagent-slots.ndjson";
    internal const string Crafts = "observations/crafts.ndjson";
    internal const string Reagents = "observations/reagents.ndjson";
    internal const string Outputs = "observations/outputs.ndjson";
    internal const string Callbacks = "observations/output-evidence.ndjson";
    internal const string Configurations = "observations/configuration-evidence.ndjson";
    internal const string Schematics = "observations/schematic-evidence.ndjson";

    internal static readonly string[] Datasets =
        [Characters, Recipes, Professions, Items, Expansions, Slots, Crafts, Reagents, Outputs, Callbacks, Configurations, Schematics];

    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        MaxDepth = 24
    };

    internal static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly JsonSerializerOptions StreamingJson = new(Json)
    {
        Converters = { new SegmentedStringConverter() }
    };
    internal sealed record Dataset(string Path, long RecordCount, long UncompressedLength, string Sha256);
    internal sealed record Manifest(string Format, int Version, Dataset[] Datasets);

    /// <summary>
    /// Writes each forward-only sequence directly to its ZIP member. The source must use the
    /// v1 key ordering and contain coherent canonical records. Returns the craft count.
    /// </summary>
    public static long Write(Stream destination, CanonicalHistoryRows rows, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using ZipArchive archive = new(destination, ZipArchiveMode.Create, leaveOpen: true);
        List<Dataset> manifest = [];
        Add(Characters, rows.Characters.Select(c => new Character(Game.From(c.Game), c.Identity.Key, c.Name, c.ClassFile)));
        Add(Recipes, rows.Recipes.Select(r => new Recipe(Game.From(r.Game), r.Id, r.Name, r.ProfessionId, r.ProfessionExpansionKey, r.MaxQuality)));
        Add(Professions, rows.Professions.Select(p => new Profession(Game.From(p.Game), p.Id, p.Name, p.ParentId)));
        Add(Items, rows.Items.Select(i => new Item(Game.From(i.Game), i.Id, i.Name, i.Quality)));
        Add(Expansions, rows.Expansions.Select(e => new Expansion(Game.From(e.Game), e.Key, e.Name)));
        Add(Slots, rows.ReagentSlots.Select(From));
        long craftCount = Add(Crafts, rows.CraftHeaders.Select(Craft.From));
        Add(Reagents, Associate(rows.Reagents, Reagent.From));
        Add(Outputs, Associate(rows.Outputs, Output.From));
        Add(Callbacks, Associate(rows.OutputEvidence, CallbackEvidence.From));
        Add(Configurations, Associate(rows.ConfigurationEvidence, ConfigurationRow));
        Add(Schematics, Associate(rows.SchematicEvidence, SchematicRow));
        cancellationToken.ThrowIfCancellationRequested();
        using (Stream stream = CreateEntry(archive, ManifestPath).Open())
            JsonSerializer.Serialize(stream, new Manifest(Format, Version, [.. manifest]), Json);
        return craftCount;

        long Add<T>(string name, IEnumerable<T> records)
        {
            long count = 0;
            using Stream stream = CreateEntry(archive, name).Open();
            using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            RecordWriter output = new(stream, hash, name, cancellationToken);
            foreach (T record in records)
            {
                cancellationToken.ThrowIfCancellationRequested();
                output.Serialize(record);
                stream.Write("\n"u8);
                hash.AppendData("\n"u8);
                count++;
            }
            manifest.Add(new(name, count, output.BytesWritten + count, Convert.ToHexStringLower(hash.GetHashAndReset())));
            return count;
        }
    }

    /// <summary>Convenience for small, already materialized canonical subsets.</summary>
    public static long Write(Stream destination, CraftHistory history, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CraftObservation[] crafts = history.Crafts.OrderBy(c => c.Identity, Comparer<CraftIdentity>.Create(CompareIdentity)).ToArray();
        CraftDimensions d = history.Dimensions;
        return Write(destination, new CanonicalHistoryRows(
            ByGame(d.Characters, c => c.Game).ThenBy(c => c.Identity.Key, TextOrder),
            ByGame(d.Recipes, r => r.Game).ThenBy(r => r.Id),
            ByGame(d.Professions, p => p.Game).ThenBy(p => p.Id),
            ByGame(d.Items, i => i.Game).ThenBy(i => i.Id),
            ByGame(d.Expansions, e => e.Game).ThenBy(e => e.Key, TextOrder),
            ByGame(d.RecipeReagentSlots, s => s.Game).ThenBy(s => s.RecipeId).ThenBy(s => s.DataSlotType).ThenBy(s => s.DataSlotIndex),
            crafts,
            Children(c => c.Reagents?.OrderBy(r => r.ItemId)),
            Children(c => c.Outputs?.OrderBy(o => o.ItemId).ThenBy(o => o.Quality)),
            Children(c => EvidenceOrder(c.Identity, c.OutputEvidence, CallbackEvidence.From, Callbacks, cancellationToken)),
            Children(c => EvidenceOrder(c.Identity, c.ConfigurationEvidence, ConfigurationRow, Configurations, cancellationToken)),
            Children(c => EvidenceOrder(c.Identity, c.RecipeSchematicEvidence, SchematicRow, Schematics, cancellationToken))), cancellationToken);

        IEnumerable<(CraftIdentity, T)> Children<T>(Func<CraftObservation, IEnumerable<T>?> select) =>
            crafts.SelectMany(c => (select(c) ?? []).Select(x => (c.Identity, x)));
    }

    public static bool HasCurrentVersionSignature(Stream source)
    {
        try
        {
            _ = ReadManifest(source, HistoryZipLayout.Read(source));
            return true;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    internal static Dictionary<string, Dataset> ReadManifest(Stream archive,
        Dictionary<string, HistoryZipLayout.Entry> entries)
    {
        HistoryZipLayout.Entry entry = entries[ManifestPath];
        if (entry.Uncompressed is <= 0 or > 16 * 1024)
            throw new InvalidDataException("Invalid history archive manifest length.");
        HistoryZipMember member = new(archive, entry);
        byte[] bytes = new byte[entry.Uncompressed];
        int position = 0;
        while (position < bytes.Length)
        {
            int read = member.Read(bytes, position, bytes.Length - position);
            if (read == 0) break;
            position += read;
        }
        Crc32 crc = new();
        crc.Update(bytes);
        if (position != bytes.Length || member.Read(new byte[1], 0, 1) != 0 || crc.Value != entry.Crc)
            throw new InvalidDataException("Invalid history archive manifest length or ZIP CRC.");
        Manifest manifest = Decode<Manifest>(bytes, ManifestPath);
        if (manifest.Format != Format)
            throw new InvalidDataException("This ZIP is not an Artisan Logbook history archive.");
        if (manifest.Version != Version)
            throw new InvalidDataException($"Unsupported history archive version {manifest.Version}. Update Companion or export a v{Version} archive.");
        Dictionary<string, Dataset> result = new(StringComparer.Ordinal);
        foreach (Dataset dataset in manifest.Datasets)
        {
            if (dataset is null || !Datasets.Contains(dataset.Path, StringComparer.Ordinal) ||
                !result.TryAdd(dataset.Path, dataset) || dataset.RecordCount < 0 ||
                dataset.UncompressedLength != entries[dataset.Path].Uncompressed ||
                dataset.Sha256.Length != 64 || !dataset.Sha256.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))
                throw new InvalidDataException("Invalid history archive manifest inventory, record counts, lengths or SHA-256 hashes.");
        }
        if (result.Count != Datasets.Length)
            throw new InvalidDataException("Invalid history archive manifest inventory: missing datasets.");
        return result;
    }

    internal static T Decode<T>(ReadOnlySpan<byte> bytes, string location) where T : class
    {
        try
        {
            _ = Utf8.GetCharCount(bytes);
            return JsonSerializer.Deserialize<T>(bytes, Json) ?? throw new JsonException("A row cannot be null.");
        }
        catch (Exception exception) when (exception is JsonException or DecoderFallbackException)
        {
            throw new InvalidDataException($"Invalid v1 history JSON in {location}: {exception.Message}", exception);
        }
    }

    internal static int CompareIdentity(CraftIdentity left, CraftIdentity right)
    {
        int order = CompareText(left.Origin, right.Origin);
        return order != 0 ? order : CompareText(left.Observation, right.Observation);
    }

    internal static int CompareGame(GameContext left, GameContext right)
    {
        int order = left.Project.CompareTo(right.Project);
        return order != 0 ? order : CompareText(left.ProgressionTrack, right.ProgressionTrack);
    }

    internal static int CompareText(string? left, string? right)
    {
        if (left is null) return right is null ? 0 : -1;
        if (right is null) return 1;
        // A shared high surrogate is already in the prefix, so its low surrogates compare directly.
        // Otherwise rank a differing high surrogate after all BMP characters, as UTF-8 does.
        int prefix = left.AsSpan().CommonPrefixLength(right);
        if (prefix == left.Length || prefix == right.Length)
            return left.Length.CompareTo(right.Length);
        int a = left[prefix], b = right[prefix];
        if (a is >= 0xd800 and <= 0xdbff) a += 0x10000;
        if (b is >= 0xd800 and <= 0xdbff) b += 0x10000;
        return a.CompareTo(b);
    }

    private static readonly IComparer<string?> TextOrder = Comparer<string?>.Create(CompareText);

    private static IOrderedEnumerable<T> ByGame<T>(IEnumerable<T> rows, Func<T, GameContext> game) =>
        rows.OrderBy(game, Comparer<GameContext>.Create(CompareGame));

    private static IEnumerable<T>? EvidenceOrder<T, TWire>(CraftIdentity identity, IEnumerable<T>? rows, Func<T, TWire> map,
        string name, CancellationToken token) where TWire : class =>
        rows?.OrderBy(r =>
        {
            TWire value = map(r);
            // Sorting this small-subset overload also serializes evidence; validate before allocating its key.
            new RecordWriter(Stream.Null, null, name, token).Serialize(new Association<TWire>(Identity.From(identity), value));
            return JsonSerializer.Serialize(value, Json);
        }, StringComparer.Ordinal);

    private sealed class RecordWriter(Stream stream, IncrementalHash? hash, string name, CancellationToken token) : IBufferWriter<byte>
    {
        private byte[] _buffer = new byte[32 * 1024];
        private int _rowBytes;
        public long BytesWritten { get; private set; }

        public void Serialize<T>(T record)
        {
            _rowBytes = 0;
            using Utf8JsonWriter writer = new(this, new JsonWriterOptions { MaxDepth = Json.MaxDepth });
            JsonSerializer.Serialize(writer, record, StreamingJson);
            writer.Flush();
        }

        public void Advance(int count)
        {
            token.ThrowIfCancellationRequested();
            if (count > MaximumRowBytes - _rowBytes)
                throw TooLarge();
            ReadOnlySpan<byte> bytes = _buffer.AsSpan(0, count);
            stream.Write(bytes);
            hash?.AppendData(bytes);
            _rowBytes += count;
            BytesWritten += count;
        }

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            if (sizeHint > MaximumRowBytes)
                throw TooLarge();
            if (sizeHint > _buffer.Length)
                Array.Resize(ref _buffer, sizeHint);
            return _buffer;
        }

        public Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;

        private InvalidDataException TooLarge() =>
            new($"A record in '{name}' exceeds the 128 MiB NDJSON record limit.");
    }

    private sealed class SegmentedStringConverter : JsonConverter<string>
    {
        public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            reader.GetString();

        public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
        {
            ReadOnlySpan<char> remaining = value;
            while (remaining.Length > 4096)
            {
                writer.WriteStringValueSegment(remaining[..4096], isFinalSegment: false);
                remaining = remaining[4096..];
            }
            writer.WriteStringValueSegment(remaining, isFinalSegment: true);
        }
    }

    private static Configuration ConfigurationRow(CraftConfigurationEvidence e) => new(e.SourceId, e.LocalKey, e.Payload);
    private static Schematic SchematicRow(CraftRecipeSchematicEvidence e) => new(e.SourceId, e.Payload);

    private static IEnumerable<Association<TWire>> Associate<T, TWire>(IEnumerable<(CraftIdentity Identity, T Value)> rows,
        Func<T, TWire> map) where TWire : class =>
        rows.Select(row => new Association<TWire>(Identity.From(row.Identity), map(row.Value)));

    private static ZipArchiveEntry CreateEntry(ZipArchive archive, string name)
    {
        ZipArchiveEntry entry = archive.CreateEntry(name, CompressionLevel.Fastest);
        entry.LastWriteTime = new DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
        return entry;
    }
}
