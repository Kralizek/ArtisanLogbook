using System.Text.RegularExpressions;

namespace ArtisanLogbook.RemoteStorage;

/// <summary>
/// A provider-neutral relative object key of '/'-separated segments. Segments are restricted to a portable
/// character set, so a key cannot be absolute, traverse upwards, name a hidden or temporary file, or contain
/// separators that a provider might interpret differently.
/// </summary>
public sealed partial record StorageKey
{
    public const int MaximumSegments = 8;

    private StorageKey(IReadOnlyList<string> segments) => Segments = segments;

    public IReadOnlyList<string> Segments { get; }

    public string Name => Segments[^1];

    public static bool IsValidSegment(string? segment) =>
        segment is not null && SegmentPattern().IsMatch(segment) && !segment.EndsWith('.');

    public static StorageKey Of(params string[] segments)
    {
        ArgumentNullException.ThrowIfNull(segments);
        if (segments.Length is 0 or > MaximumSegments)
            throw new ArgumentException($"A storage key has 1 to {MaximumSegments} segments.", nameof(segments));
        foreach (string segment in segments)
        {
            if (!IsValidSegment(segment))
                throw new ArgumentException("A storage key segment contains unsupported characters.", nameof(segments));
        }
        return new([.. segments]);
    }

    public StorageKey Child(string segment) => Of([.. Segments, segment]);

    public bool Equals(StorageKey? other) => other is not null && Segments.SequenceEqual(other.Segments, StringComparer.Ordinal);

    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(ToString());

    public override string ToString() => string.Join('/', Segments);

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,127}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex SegmentPattern();
}
