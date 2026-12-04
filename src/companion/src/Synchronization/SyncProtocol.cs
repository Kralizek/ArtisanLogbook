using System.Buffers;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

using ArtisanLogbook.RemoteStorage;

namespace ArtisanLogbook.Synchronization;

/// <summary>
/// The immutable metadata of one published batch. The batch covers the publishing database's revisions in
/// (<see cref="FromRevision"/>, <see cref="ThroughRevision"/>]; revisions are meaningful only within
/// <see cref="Database"/> and their order only within <see cref="Stream"/>.
/// </summary>
public sealed record BatchDescriptor(
    Guid Namespace, Guid Device, Guid Database, Guid Stream, long Sequence,
    long FromRevision, long ThroughRevision, long PayloadLength, string PayloadSha256)
{
    public long ChangeCount => ThroughRevision - FromRevision;
}

/// <summary>
/// Synchronization protocol v1: a namespace marker at the root and, per publisher stream, sequentially numbered
/// immutable C15 payloads whose small JSON descriptors are written last and act as commit markers.
/// </summary>
public static partial class SyncProtocol
{
    public const string Format = "ArtisanLogbookSync";
    public const int Version = 1;
    public const string MarkerName = "artisan-logbook-sync.json";
    public const string StreamsFolderName = "streams";
    public const int MaximumMetadataBytes = 16 * 1024;
    public const long MaximumSequence = 999_999_999_999;

    private const string NamespaceKind = "namespace";
    private const string BatchKind = "batch";

    public static StorageKey MarkerKey { get; } = StorageKey.Of(MarkerName);

    public static StorageKey StreamsFolder { get; } = StorageKey.Of(StreamsFolderName);

    public static StorageKey StreamFolder(Guid stream) => StreamsFolder.Child(stream.ToString("N"));

    public static StorageKey PayloadKey(Guid stream, long sequence) =>
        StreamFolder(stream).Child(SequenceName(sequence) + ".alhistory");

    public static StorageKey DescriptorKey(Guid stream, long sequence) =>
        StreamFolder(stream).Child(SequenceName(sequence) + ".json");

    public static bool TryParseStreamFolder(string name, out Guid stream) =>
        Guid.TryParseExact(name, "N", out stream) && string.Equals(stream.ToString("N"), name, StringComparison.Ordinal);

    public static bool TryParseDescriptorName(string name, out long sequence)
    {
        sequence = 0;
        Match match = DescriptorNamePattern().Match(name);
        return match.Success
            && long.TryParse(match.Groups[1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out sequence)
            && sequence is >= 1 and <= MaximumSequence;
    }

    public static bool IsPayloadName(string name, long sequence) =>
        string.Equals(name, SequenceName(sequence) + ".alhistory", StringComparison.Ordinal);

    public static byte[] EncodeMarker(Guid namespaceId) => Encode(writer =>
    {
        WriteHeader(writer, NamespaceKind);
        writer.WriteString("namespace", namespaceId.ToString("D"));
    });

    public static Guid DecodeMarker(ReadOnlySpan<byte> json)
    {
        using JsonDocument document = Parse(json);
        JsonElement root = document.RootElement;
        RequireMembers(root, ["format", "version", "kind", "namespace"]);
        RequireHeader(root, NamespaceKind);
        Guid namespaceId = ReadGuid(root, "namespace");
        return namespaceId != Guid.Empty ? namespaceId : throw Invalid("The synchronization namespace cannot be empty.");
    }

    public static byte[] EncodeDescriptor(BatchDescriptor descriptor)
    {
        Validate(descriptor);
        return Encode(writer =>
        {
            WriteHeader(writer, BatchKind);
            writer.WriteString("namespace", descriptor.Namespace.ToString("D"));
            writer.WriteString("device", descriptor.Device.ToString("D"));
            writer.WriteString("database", descriptor.Database.ToString("D"));
            writer.WriteString("stream", descriptor.Stream.ToString("D"));
            writer.WriteNumber("sequence", descriptor.Sequence);
            writer.WriteNumber("fromRevision", descriptor.FromRevision);
            writer.WriteNumber("throughRevision", descriptor.ThroughRevision);
            writer.WriteStartObject("payload");
            writer.WriteString("format", "alhistory-v1");
            writer.WriteNumber("length", descriptor.PayloadLength);
            writer.WriteString("sha256", descriptor.PayloadSha256);
            writer.WriteEndObject();
        });
    }

    /// <summary>Strictly decodes descriptor metadata; unknown versions, members or malformed values are rejected.</summary>
    public static BatchDescriptor DecodeDescriptor(ReadOnlySpan<byte> json)
    {
        using JsonDocument document = Parse(json);
        JsonElement root = document.RootElement;
        RequireMembers(root,
            ["format", "version", "kind", "namespace", "device", "database", "stream", "sequence",
                "fromRevision", "throughRevision", "payload"]);
        RequireHeader(root, BatchKind);
        JsonElement payload = root.GetProperty("payload");
        RequireMembers(payload, ["format", "length", "sha256"]);
        if (ReadString(payload, "format") != "alhistory-v1")
            throw Invalid("The batch payload format is not supported.");
        BatchDescriptor descriptor = new(
            ReadGuid(root, "namespace"), ReadGuid(root, "device"), ReadGuid(root, "database"), ReadGuid(root, "stream"),
            ReadInt64(root, "sequence"), ReadInt64(root, "fromRevision"), ReadInt64(root, "throughRevision"),
            ReadInt64(payload, "length"), ReadString(payload, "sha256"));
        Validate(descriptor);
        return descriptor;
    }

    private static void Validate(BatchDescriptor descriptor)
    {
        if (descriptor.Sequence is < 1 or > MaximumSequence)
            throw Invalid("The batch sequence is out of range.");
        if (descriptor.FromRevision < 0 || descriptor.ThroughRevision <= descriptor.FromRevision)
            throw Invalid("The batch revision range is empty or negative.");
        if (descriptor.Sequence == 1 && descriptor.FromRevision != 0)
            throw Invalid("The first batch of a stream must start at revision zero.");
        if (descriptor.PayloadLength <= 0)
            throw Invalid("The batch payload length must be positive.");
        if (!Sha256Pattern().IsMatch(descriptor.PayloadSha256))
            throw Invalid("The batch payload digest is malformed.");
        if (descriptor.Namespace == Guid.Empty || descriptor.Device == Guid.Empty
            || descriptor.Database == Guid.Empty || descriptor.Stream == Guid.Empty)
            throw Invalid("The batch identity is incomplete.");
    }

    private static string SequenceName(long sequence)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(sequence, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(sequence, MaximumSequence);
        return sequence.ToString("D12", CultureInfo.InvariantCulture);
    }

    private static byte[] Encode(Action<Utf8JsonWriter> write)
    {
        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            write(writer);
            writer.WriteEndObject();
        }
        if (buffer.WrittenCount > MaximumMetadataBytes)
            throw new InvalidOperationException("Synchronization metadata exceeds its size limit.");
        return buffer.WrittenSpan.ToArray();
    }

    private static void WriteHeader(Utf8JsonWriter writer, string kind)
    {
        writer.WriteString("format", Format);
        writer.WriteNumber("version", Version);
        writer.WriteString("kind", kind);
    }

    private static JsonDocument Parse(ReadOnlySpan<byte> json)
    {
        if (json.Length > MaximumMetadataBytes)
            throw Invalid("Synchronization metadata exceeds its size limit.");
        try
        {
            return JsonDocument.Parse(json.ToArray(), new JsonDocumentOptions { MaxDepth = 4 });
        }
        catch (JsonException exception)
        {
            throw Invalid("Synchronization metadata is not valid JSON.", exception);
        }
    }

    private static void RequireHeader(JsonElement root, string kind)
    {
        if (ReadString(root, "format") != Format)
            throw Invalid("The metadata is not Artisan Logbook synchronization metadata.");
        if (root.GetProperty("version").ValueKind != JsonValueKind.Number
            || !root.GetProperty("version").TryGetInt32(out int version) || version != Version)
            throw Invalid("The synchronization protocol version is not supported.");
        if (ReadString(root, "kind") != kind)
            throw Invalid($"The metadata is not a synchronization {kind}.");
    }

    private static void RequireMembers(JsonElement element, IReadOnlyCollection<string> names)
    {
        if (element.ValueKind != JsonValueKind.Object)
            throw Invalid("Synchronization metadata must be a JSON object.");
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (JsonProperty property in element.EnumerateObject())
        {
            if (!names.Contains(property.Name) || !seen.Add(property.Name))
                throw Invalid("Synchronization metadata contains unexpected or duplicated members.");
        }
        if (seen.Count != names.Count)
            throw Invalid("Synchronization metadata is missing required members.");
    }

    private static string ReadString(JsonElement element, string name)
    {
        JsonElement value = element.GetProperty(name);
        if (value.ValueKind != JsonValueKind.String)
            throw Invalid($"Synchronization metadata member '{name}' must be a string.");
        return value.GetString()!;
    }

    private static long ReadInt64(JsonElement element, string name)
    {
        JsonElement value = element.GetProperty(name);
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out long number))
            throw Invalid($"Synchronization metadata member '{name}' must be an integer.");
        return number;
    }

    private static Guid ReadGuid(JsonElement element, string name)
    {
        string text = ReadString(element, name);
        if (!Guid.TryParseExact(text, "D", out Guid value) || !string.Equals(value.ToString("D"), text, StringComparison.Ordinal))
            throw Invalid($"Synchronization metadata member '{name}' must be a lowercase GUID.");
        return value;
    }

    private static InvalidDataException Invalid(string message, Exception? inner = null) => new(message, inner);

    [GeneratedRegex("^([0-9]{12})\\.json$", RegexOptions.CultureInvariant)]
    private static partial Regex DescriptorNamePattern();

    [GeneratedRegex("^[0-9a-f]{64}$", RegexOptions.CultureInvariant)]
    private static partial Regex Sha256Pattern();
}
