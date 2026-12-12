using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ArtisanLogbook.RemoteStorage.OneDrive;

/// <summary>
/// Sanitized description of one Microsoft Graph or upload-session exchange for troubleshooting. It never contains
/// access or refresh tokens, authorization headers, query strings, preauthenticated URLs or payload bytes: Graph
/// endpoints are reduced to their path, other hosts to the host name, and error messages are bounded and redacted.
/// </summary>
public sealed partial record OneDriveRequestDiagnostics
{
    private const int MaximumMessageLength = 300;

    public required string Method { get; init; }

    /// <summary>What the provider was doing, for example "create an upload session".</summary>
    public string? Operation { get; init; }

    /// <summary>Graph path without query (item IDs included), or a placeholder naming only the host of other URLs.</summary>
    public required string Endpoint { get; init; }

    public int? Status { get; init; }

    public string? ErrorCode { get; init; }

    public string? InnerErrorCode { get; init; }

    /// <summary>The Graph error message, bounded and with URLs and token-like values redacted.</summary>
    public string? ErrorMessage { get; init; }

    public string? RequestId { get; init; }

    public string? ClientRequestId { get; init; }

    /// <summary>The service <c>Date</c> header, useful to correlate with Microsoft support.</summary>
    public DateTimeOffset? Date { get; init; }

    public OneDriveAccessMode? AccessMode { get; init; }

    /// <summary>Safe request properties, such as the upload-session item fields; never content.</summary>
    public string? Request { get; init; }

    /// <summary>True for failures reported to the caller (they carry an operation); an expected 404 probe is not one.</summary>
    public bool IsFailure => Operation is not null;

    public override string ToString()
    {
        StringBuilder text = new($"{Method} {Endpoint}");
        text.Append(Status is { } status ? $" -> HTTP {status}" : " -> no response");
        Append(text, "error", ErrorCode);
        Append(text, "inner error", InnerErrorCode);
        Append(text, "message", ErrorMessage is null ? null : $"\"{ErrorMessage}\"");
        Append(text, "operation", Operation);
        Append(text, "authorization", AccessMode?.ToString());
        Append(text, "request", Request);
        Append(text, "request-id", RequestId);
        Append(text, "client-request-id", ClientRequestId);
        Append(text, "date", Date?.ToUniversalTime().ToString("u"));
        return text.ToString();

        static void Append(StringBuilder text, string name, string? value)
        {
            if (value is not null)
                text.Append("; ").Append(name).Append(' ').Append(value);
        }
    }

    /// <summary>The path of a Graph URL, or only the host of any other (preauthenticated) URL.</summary>
    public static string EndpointOf(Uri uri, Uri graphBaseAddress) =>
        string.Equals(uri.Host, graphBaseAddress.Host, StringComparison.OrdinalIgnoreCase) && uri.Scheme == Uri.UriSchemeHttps
            ? uri.AbsolutePath
            : $"<preauthenticated URL on {uri.Host}>";

    internal static OneDriveRequestDiagnostics FromHeaders(HttpRequestMessage? sent, Uri graphBaseAddress,
        HttpResponseMessage? response, OneDriveAccessMode? accessMode, string? operation = null, string? request = null) => new()
        {
            Method = sent?.Method.Method ?? "?",
            Operation = operation,
            Endpoint = sent?.RequestUri is { } uri ? EndpointOf(uri, graphBaseAddress) : "<unknown>",
            Status = response is null ? null : (int)response.StatusCode,
            RequestId = response is null ? null : SafeIdentifier(Header(response.Headers, "request-id")),
            // Graph echoes the correlation ID it was sent; the sent value identifies the request even without the echo.
            ClientRequestId = SafeIdentifier((response is null ? null : Header(response.Headers, "client-request-id"))
                ?? (sent is null ? null : Header(sent.Headers, "client-request-id"))),
            Date = response?.Headers.Date,
            AccessMode = accessMode,
            Request = request
        };

    /// <summary>Adds the Graph error fields read from a bounded error body to header-only diagnostics.</summary>
    internal OneDriveRequestDiagnostics WithError(ReadOnlySpan<byte> body)
    {
        if (body.IsEmpty)
            return this;
        try
        {
            if (JsonNode.Parse(body)?["error"] is not JsonObject error)
                return this;
            JsonObject? inner = (error["innerError"] ?? error["innererror"]) as JsonObject;
            return this with
            {
                ErrorCode = SafeCode(error["code"]),
                InnerErrorCode = SafeCode(inner?["code"]),
                ErrorMessage = SanitizeMessage(Text(error["message"])),
                RequestId = RequestId ?? SafeIdentifier(Text(inner?["request-id"])),
                ClientRequestId = ClientRequestId ?? SafeIdentifier(Text(inner?["client-request-id"]))
            };
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or FormatException)
        {
            return this;
        }
    }

    internal static string? SafeCode(JsonNode? node) =>
        Text(node) is { Length: > 0 and <= 64 } code && code.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-')
            ? code : null;

    internal static string? SanitizeMessage(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return null;
        string redacted = UrlPattern().Replace(message, "<url>");
        redacted = TokenPattern().Replace(redacted, "<redacted>");
        StringBuilder text = new(Math.Min(redacted.Length, MaximumMessageLength));
        foreach (char c in redacted)
        {
            if (text.Length >= MaximumMessageLength)
            {
                text.Append('…');
                break;
            }
            text.Append(char.IsControl(c) || c == '"' ? ' ' : c);
        }
        return text.ToString().Trim();
    }

    private static string? SafeIdentifier(string? value) =>
        value is { Length: > 0 and <= 64 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')
            ? value : null;

    private static string? Header(HttpHeaders headers, string name) =>
        headers.TryGetValues(name, out IEnumerable<string>? values) ? values.FirstOrDefault() : null;

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue(out string? text) ? text : null;

    [GeneratedRegex(@"[a-zA-Z][a-zA-Z0-9+.-]*://\S+")]
    private static partial Regex UrlPattern();

    /// <summary>JWT-like values and long opaque strings that could be credentials or signatures.</summary>
    [GeneratedRegex(@"\beyJ[A-Za-z0-9_\-]+(\.[A-Za-z0-9_\-]+)*|[A-Za-z0-9_\-+/=]{40,}")]
    private static partial Regex TokenPattern();
}
