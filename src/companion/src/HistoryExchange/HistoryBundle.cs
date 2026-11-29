using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

using ArtisanLogbook.History;

namespace ArtisanLogbook.HistoryExchange;

/// <summary>Encodes and decodes canonical history without owning a source or destination store.</summary>
public static class HistoryBundle
{
    private static ReadOnlySpan<byte> Magic => "ALHISTORY"u8;
    private const byte Version = 1;
    private const int HeaderSize = 9 + 1 + 4 + 4 + 32;
    private const int MaxPayloadSize = 64 * 1024 * 1024;
    private const int MaxCompressedSize = 65 * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        MaxDepth = 24
    };

    public static void Write(Stream destination, CraftHistory history)
    {
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(HistoryPayloadV1.From(history, Json), Json);
        if (payload.Length > MaxPayloadSize)
            throw new InvalidDataException("History exceeds the 64 MiB uncompressed bundle limit.");

        byte[] compressed = new byte[BrotliEncoder.GetMaxCompressedLength(payload.Length)];
        if (!BrotliEncoder.TryCompress(payload, compressed, out int compressedLength, quality: 4, window: 22) ||
            compressedLength > MaxCompressedSize)
            throw new InvalidDataException("History exceeds the 65 MiB compressed bundle limit.");

        Span<byte> header = stackalloc byte[HeaderSize];
        Magic.CopyTo(header);
        header[9] = Version;
        BinaryPrimitives.WriteInt32LittleEndian(header[10..], payload.Length);
        BinaryPrimitives.WriteInt32LittleEndian(header[14..], compressedLength);
        SHA256.HashData(payload, header[18..]);
        destination.Write(header);
        destination.Write(compressed.AsSpan(0, compressedLength));
    }

    public static CraftHistory Read(Stream source)
    {
        Span<byte> header = stackalloc byte[HeaderSize];
        ReadExactly(source, header[..10]);
        if (!header[..9].SequenceEqual(Magic))
            throw new InvalidDataException("This is not an Artisan Logbook history bundle.");
        if (header[9] != Version)
            throw new InvalidDataException($"Unsupported history bundle version {header[9]}. Update Companion or export a v{Version} bundle.");
        ReadExactly(source, header[10..]);

        int payloadLength = BinaryPrimitives.ReadInt32LittleEndian(header[10..]);
        int compressedLength = BinaryPrimitives.ReadInt32LittleEndian(header[14..]);
        if (payloadLength is <= 0 or > MaxPayloadSize || compressedLength is <= 0 or > MaxCompressedSize)
            throw new InvalidDataException("Invalid history bundle lengths (limits: 64 MiB JSON, 65 MiB compressed).");

        byte[] compressed = new byte[compressedLength];
        ReadExactly(source, compressed);
        if (source.ReadByte() != -1)
            throw new InvalidDataException("Unexpected bytes after the history bundle.");

        // The extra byte lets the decoder distinguish an exact fit from excess output.
        byte[] expanded = new byte[payloadLength + 1];
        using BrotliDecoder decoder = new();
        if (decoder.Decompress(compressed, expanded, out int consumed, out int written) != OperationStatus.Done ||
            consumed != compressedLength || written != payloadLength)
            throw new InvalidDataException("Invalid or truncated Brotli history payload, or a length mismatch.");

        ReadOnlySpan<byte> payload = expanded.AsSpan(0, payloadLength);
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(payload, digest);
        if (!digest.SequenceEqual(header[18..]))
            throw new InvalidDataException("History bundle SHA-256 integrity check failed; obtain a fresh copy.");

        try
        {
            return (JsonSerializer.Deserialize<HistoryPayloadV1>(payload, Json) ??
                throw new JsonException("History payload cannot be null.")).ToHistory();
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException)
        {
            throw new InvalidDataException($"Invalid v{Version} history payload: {exception.Message}", exception);
        }
    }

    public static bool HasCurrentVersionSignature(Stream source)
    {
        Span<byte> signature = stackalloc byte[Magic.Length + 1];
        return source.ReadAtLeast(signature, signature.Length, false) == signature.Length &&
            signature[..^1].SequenceEqual(Magic) && signature[^1] == Version;
    }

    private static void ReadExactly(Stream source, Span<byte> buffer)
    {
        if (source.ReadAtLeast(buffer, buffer.Length, false) != buffer.Length)
            throw new InvalidDataException("The history bundle is truncated.");
    }
}
