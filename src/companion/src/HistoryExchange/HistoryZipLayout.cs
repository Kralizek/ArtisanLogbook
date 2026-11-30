using System.Buffers.Binary;
using System.Text;

using ICSharpCode.SharpZipLib;
using ICSharpCode.SharpZipLib.Zip.Compression;

namespace ArtisanLogbook.HistoryExchange;

// ZipArchive deliberately accepts more than the exchange profile (including trailing data).
// Check the small directory before allowing ZipArchive to allocate entries or open payloads.
internal static class HistoryZipLayout
{
    private const uint EndSignature = 0x06054b50, LocatorSignature = 0x07064b50, Zip64EndSignature = 0x06064b50;
    private const uint CentralSignature = 0x02014b50, LocalSignature = 0x04034b50, DescriptorSignature = 0x08074b50;
    private const int DeflateLevelFlags = 6, DescriptorFlag = 8, Utf8Flag = 1 << 11;

    internal sealed record Entry(string Name, long Offset, long Compressed, long Uncompressed, uint Crc, int Flags, int Method)
    {
        internal long DataOffset { get; init; }
    }

    internal static Dictionary<string, Entry> Read(Stream input)
    {
        if (!input.CanSeek)
            throw new ArgumentException("Archive validation requires a seekable stream.", nameof(input));
        long endOffset = input.Length - 22;
        if (endOffset < 0)
            throw new InvalidDataException("This is not an Artisan Logbook history archive, or the ZIP is truncated.");
        Span<byte> end = stackalloc byte[22];
        ReadAt(input, endOffset, end);
        if (U32(end) != EndSignature)
            throw new InvalidDataException("This is not an Artisan Logbook history archive, or the ZIP is truncated or has trailing data.");
        Require(U32(end[4..]) == 0 && U16(end[8..]) == U16(end[10..]) && U16(end[20..]) == 0,
            "Multi-disk ZIPs and archive comments are unsupported.");
        long count = U16(end[10..]), size = U32(end[12..]), directory = U32(end[16..]);
        long directoryEnd = endOffset;

        if (count == ushort.MaxValue || size == uint.MaxValue || directory == uint.MaxValue)
        {
            long locatorOffset = endOffset - 20;
            Span<byte> locator = stackalloc byte[20];
            ReadAt(input, locatorOffset, locator);
            Require(U32(locator) == LocatorSignature && U32(locator[4..]) == 0 && U32(locator[16..]) == 1, "Invalid ZIP64 locator.");
            long zip64Offset = U64(locator[8..]);
            Span<byte> zip64 = stackalloc byte[56];
            ReadAt(input, zip64Offset, zip64);
            Require(U32(zip64) == Zip64EndSignature && U64(zip64[4..]) == 44 && zip64Offset == locatorOffset - 56 &&
                U32(zip64[16..]) == 0 && U32(zip64[20..]) == 0 && U64(zip64[24..]) == U64(zip64[32..]),
                "Invalid or unsupported ZIP64 directory.");
            count = Expand(count, ushort.MaxValue, U64(zip64[32..]));
            size = Expand(size, uint.MaxValue, U64(zip64[40..]));
            directory = Expand(directory, uint.MaxValue, U64(zip64[48..]));
            directoryEnd = zip64Offset;
        }

        int expectedCount = HistoryBundle.Datasets.Length + 1;
        Require(count == expectedCount, "Unexpected ZIP entry inventory (missing, unknown or duplicate entries).");
        Require(directory <= directoryEnd && size == directoryEnd - directory, "Invalid ZIP directory extent.");
        input.Position = directory;
        HashSet<string> expected = [.. HistoryBundle.Datasets, HistoryBundle.ManifestPath];
        List<Entry> entries = new(expectedCount);
        Span<byte> header = stackalloc byte[46];
        for (int i = 0; i < expectedCount; i++)
        {
            Read(input, header);
            Require(U32(header) == CentralSignature && U16(header[6..]) <= 45 &&
                U16(header[32..]) == 0 && U16(header[34..]) == 0, "Invalid or unsupported central directory entry.");
            int flags = U16(header[8..]), method = U16(header[10..]);
            Require((flags & ~(DeflateLevelFlags | DescriptorFlag | Utf8Flag)) == 0 && method is 0 or 8,
                "Unsupported ZIP entry features (flags or compression method).");
            uint attributes = U32(header[38..]);
            int unixType = (int)(attributes >> 28);
            Require((attributes & 0x18) == 0 && unixType is 0 or 8, "Unexpected ZIP directory or special file entry.");
            string name = ReadName(input, U16(header[28..]));
            Require(expected.Remove(name), $"Unexpected or duplicate ZIP entry '{name}'.");
            var (compressed, uncompressed, offset) = Sizes(input, U16(header[30..]), U32(header[20..]),
                U32(header[24..]), U32(header[42..]));
            Require(method != 0 || compressed == uncompressed, "Stored ZIP entry has inconsistent sizes.");
            entries.Add(new(name, offset, compressed, uncompressed, U32(header[16..]), flags, method));
        }
        Require(input.Position == directoryEnd, "Unexpected bytes in the ZIP directory.");
        entries.Sort((left, right) => left.Offset.CompareTo(right.Offset));
        Require(entries[0].Offset == 0, "Unexpected bytes before the first ZIP entry.");
        Dictionary<string, Entry> result = new(expectedCount, StringComparer.Ordinal);
        for (int i = 0; i < entries.Count; i++)
        {
            Entry entry = entries[i];
            long dataOffset = CheckLocal(input, entry, i + 1 < entries.Count ? entries[i + 1].Offset : directory);
            result.Add(entry.Name, entry with { DataOffset = dataOffset });
        }
        return result;
    }

    private static long CheckLocal(Stream input, Entry entry, long next)
    {
        Span<byte> local = stackalloc byte[30];
        ReadAt(input, entry.Offset, local);
        Require(U32(local) == LocalSignature && U16(local[4..]) <= 45 &&
            U16(local[6..]) == entry.Flags && U16(local[8..]) == entry.Method &&
            ReadName(input, U16(local[26..])) == entry.Name, "Local ZIP entry disagrees with the directory.");
        var (compressed, uncompressed, _) = Sizes(input, U16(local[28..]), U32(local[18..]), U32(local[22..]), 0);
        Require(input.Position <= next && entry.Compressed <= next - input.Position, "ZIP entries overlap or are truncated.");
        long start = input.Position, dataEnd = start + entry.Compressed;
        uint crc = U32(local[14..]);
        if ((entry.Flags & DescriptorFlag) == 0)
        {
            Require(crc == entry.Crc && compressed == entry.Compressed && uncompressed == entry.Uncompressed && dataEnd == next,
                "Local ZIP CRC or sizes disagree with the directory, or the entry has trailing data.");
            return start;
        }

        Require(crc == 0 && compressed == 0 && uncompressed == 0, "Invalid ZIP descriptor placeholders.");
        long descriptorSize = next - dataEnd;
        bool wide = descriptorSize is 20 or 24;
        Require(descriptorSize is 12 or 16 or 20 or 24, "Invalid ZIP data descriptor extent.");
        Span<byte> descriptor = stackalloc byte[24];
        ReadAt(input, dataEnd, descriptor[..(int)descriptorSize]);
        if (descriptorSize is 16 or 24)
        {
            Require(U32(descriptor) == DescriptorSignature, "Invalid ZIP data descriptor signature.");
            descriptor = descriptor[4..];
        }
        Require(U32(descriptor) == entry.Crc &&
            (wide ? U64(descriptor[4..]) : U32(descriptor[4..])) == entry.Compressed &&
            (wide ? U64(descriptor[12..]) : U32(descriptor[8..])) == entry.Uncompressed,
            "ZIP data descriptor disagrees with the directory.");
        return start;
    }

    private static (long Compressed, long Uncompressed, long Offset) Sizes(Stream input, int length,
        long compressed, long uncompressed, long offset)
    {
        int values = (compressed == uint.MaxValue ? 1 : 0) + (uncompressed == uint.MaxValue ? 1 : 0) + (offset == uint.MaxValue ? 1 : 0);
        if (values == 0)
        {
            Require(length == 0, "Unsupported ZIP extra field.");
            return (compressed, uncompressed, offset);
        }
        Require(length == 4 + 8 * values, "Missing or unsupported ZIP64 extra field.");
        Span<byte> extra = stackalloc byte[28];
        Read(input, extra[..length]);
        Require(U16(extra) == 1 && U16(extra[2..]) == length - 4, "Invalid ZIP64 extra field.");
        int position = 4;
        if (uncompressed == uint.MaxValue) { uncompressed = U64(extra[position..]); position += 8; }
        if (compressed == uint.MaxValue) { compressed = U64(extra[position..]); position += 8; }
        if (offset == uint.MaxValue) offset = U64(extra[position..]);
        return (compressed, uncompressed, offset);
    }

    private static long Expand(long classic, long sentinel, long wide)
    {
        Require(classic == sentinel || classic == wide, "Classic and ZIP64 directory fields disagree.");
        return wide;
    }

    private static string ReadName(Stream input, int length)
    {
        Require(length is > 0 and <= 64, "Unexpected ZIP entry name.");
        Span<byte> name = stackalloc byte[length];
        Read(input, name);
        // The entire permitted inventory is ASCII. Other bytes cannot alias a permitted path.
        return Encoding.ASCII.GetString(name);
    }

    private static void ReadAt(Stream input, long position, Span<byte> bytes)
    {
        Require(position >= 0 && position <= input.Length - bytes.Length, "Truncated ZIP metadata.");
        input.Position = position;
        Read(input, bytes);
    }

    private static void Read(Stream input, Span<byte> bytes) =>
        Require(input.ReadAtLeast(bytes, bytes.Length, false) == bytes.Length, "Truncated ZIP metadata.");

    private static ushort U16(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt16LittleEndian(bytes);
    private static uint U32(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt32LittleEndian(bytes);
    private static long U64(ReadOnlySpan<byte> bytes)
    {
        ulong value = BinaryPrimitives.ReadUInt64LittleEndian(bytes);
        Require(value <= long.MaxValue, "ZIP64 field exceeds platform stream limits.");
        return (long)value;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }
}

// ZipArchive truncates inflation at the advertised uncompressed size. Use a raw
// inflater on import so we can also reject hidden output and unused compressed bytes.
internal sealed class HistoryZipMember(Stream archive, HistoryZipLayout.Entry entry)
{
    private readonly string _name = entry.Name;
    private readonly Inflater? _inflater = entry.Method == 8 ? new(noHeader: true) : null;
    private readonly byte[]? _compressed = entry.Method == 8 ? new byte[32 * 1024] : null;
    private long _position = entry.DataOffset;
    private long _remaining = entry.Compressed;

    internal int Read(byte[] buffer, int offset, int count)
    {
        if (_inflater is null)
            return ReadCompressed(buffer.AsSpan(offset, count));

        try
        {
            while (true)
            {
                int size = _inflater.Inflate(buffer, offset, count);
                if (size != 0) return size;
                if (_inflater.IsFinished)
                {
                    if (_remaining != 0 || _inflater.RemainingInput != 0)
                        throw new InvalidDataException($"Trailing compressed bytes in ZIP entry '{_name}'.");
                    return 0;
                }
                if (!_inflater.IsNeedingInput)
                    throw new InvalidDataException($"Invalid Deflate data in ZIP entry '{_name}'.");
                int input = ReadCompressed(_compressed);
                if (input == 0)
                    throw new InvalidDataException($"Truncated Deflate data in ZIP entry '{_name}'.");
                _inflater.SetInput(_compressed!, 0, input);
            }
        }
        catch (SharpZipBaseException exception)
        {
            throw new InvalidDataException($"Invalid Deflate data in ZIP entry '{_name}'.", exception);
        }
    }

    private int ReadCompressed(Span<byte> buffer)
    {
        int size = (int)Math.Min(_remaining, buffer.Length);
        if (size == 0) return 0;
        archive.Position = _position;
        if (archive.ReadAtLeast(buffer[..size], size, false) != size)
            throw new InvalidDataException($"Truncated ZIP entry '{_name}'.");
        _position += size;
        _remaining -= size;
        return size;
    }
}
