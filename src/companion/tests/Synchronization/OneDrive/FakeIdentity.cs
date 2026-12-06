using System.Net;
using System.Text;
using System.Text.Json.Nodes;

using ArtisanLogbook.RemoteStorage.OneDrive;

using Microsoft.Identity.Client;

namespace Tests.OneDrive;

/// <summary>
/// Emulates the Microsoft identity platform v2.0 endpoints MSAL uses for personal accounts (device code, token and
/// refresh grants) so the real MSAL public client can be exercised without network access.
/// </summary>
internal sealed class FakeIdentity : HttpMessageHandler, IMsalHttpClientFactory
{
    public const string ConsumersTenant = "9188040d-6c67-4c5b-b112-36a304b66dad";
    private readonly Lock _gate = new();
    private int _issued;

    public string ClientId { get; set; } = "11111111-2222-3333-4444-555555555555";

    /// <summary>The account the next interactive sign-in returns.</summary>
    public string UserObjectId { get; set; } = "00000000-0000-0000-aaaa-000000000001";

    public string Username { get; set; } = "player@example.test";

    public int ExpiresIn { get; set; } = 3600;

    /// <summary>When set, refresh-token grants fail with this OAuth error (e.g. invalid_grant = revoked consent).</summary>
    public string? RefreshError { get; set; }

    public int DeviceCodeRequests { get; private set; }

    public int RefreshGrants { get; private set; }

    public HashSet<string> IssuedTokens { get; } = new(StringComparer.Ordinal);

    public List<string> RequestedScopes { get; } = [];

    public HttpClient GetHttpClient() => new(this, disposeHandler: false);

    public OneDriveAuthenticationOptions Options => new() { HttpClientFactory = this };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        string path = request.RequestUri!.AbsolutePath;
        Dictionary<string, string> form = request.Content is null ? [] : ParseForm(await request.Content.ReadAsStringAsync(cancellationToken));
        lock (_gate)
        {
            if (form.TryGetValue("scope", out string? scope))
                RequestedScopes.Add(scope);
            if (!path.StartsWith("/consumers/", StringComparison.Ordinal))
                return Json(HttpStatusCode.BadRequest, Error("invalid_request", "AADSTS90002: Unexpected tenant."));
            if (form.TryGetValue("client_id", out string? client) && client != ClientId)
                return Json(HttpStatusCode.BadRequest, Error("unauthorized_client", "AADSTS700016: Unknown application."));
            if (path.EndsWith("/oauth2/v2.0/devicecode", StringComparison.Ordinal))
            {
                DeviceCodeRequests++;
                return Json(HttpStatusCode.OK, new JsonObject
                {
                    ["user_code"] = "TESTCODE",
                    ["device_code"] = "device-code-secret",
                    ["verification_uri"] = "https://microsoft.com/devicelogin",
                    ["expires_in"] = 900,
                    ["interval"] = 1,
                    ["message"] = "To sign in, open https://microsoft.com/devicelogin and enter the code TESTCODE."
                });
            }
            if (path.EndsWith("/oauth2/v2.0/token", StringComparison.Ordinal))
            {
                string grant = form.GetValueOrDefault("grant_type") ?? "";
                if (grant == "refresh_token")
                {
                    RefreshGrants++;
                    if (RefreshError is not null)
                        return Json(HttpStatusCode.BadRequest, Error(RefreshError, "AADSTS70000: The grant is no longer valid."));
                }
                else if (grant is not ("device_code" or "urn:ietf:params:oauth:grant-type:device_code"))
                    return Json(HttpStatusCode.BadRequest, Error("unsupported_grant_type", "Unsupported."));
                return Json(HttpStatusCode.OK, Token());
            }
            return Json(HttpStatusCode.NotFound, Error("invalid_request", "Unknown endpoint."));
        }
    }

    private JsonObject Token()
    {
        string access = $"access-{++_issued}";
        IssuedTokens.Add(access);
        return new JsonObject
        {
            ["token_type"] = "Bearer",
            ["scope"] = "Files.ReadWrite.AppFolder openid profile offline_access",
            ["expires_in"] = ExpiresIn,
            ["ext_expires_in"] = ExpiresIn,
            ["access_token"] = access,
            ["refresh_token"] = $"refresh-{_issued}",
            ["id_token"] = IdToken(),
            ["client_info"] = Base64Url(new JsonObject { ["uid"] = UserObjectId, ["utid"] = ConsumersTenant }.ToJsonString())
        };
    }

    private string IdToken()
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string header = Base64Url("""{"alg":"none","typ":"JWT"}""");
        string payload = Base64Url(new JsonObject
        {
            ["aud"] = ClientId,
            ["iss"] = $"https://login.microsoftonline.com/{ConsumersTenant}/v2.0",
            ["iat"] = now,
            ["nbf"] = now,
            ["exp"] = now + 3600,
            ["name"] = "Test Player",
            ["oid"] = UserObjectId,
            ["sub"] = "subject-" + UserObjectId,
            ["tid"] = ConsumersTenant,
            ["preferred_username"] = Username,
            ["ver"] = "2.0"
        }.ToJsonString());
        return $"{header}.{payload}.";
    }

    private static JsonObject Error(string code, string description) => new()
    {
        ["error"] = code,
        ["error_description"] = description,
        ["error_codes"] = new JsonArray(70000),
        ["timestamp"] = DateTimeOffset.UtcNow.ToString("u"),
        ["trace_id"] = Guid.NewGuid().ToString(),
        ["correlation_id"] = Guid.NewGuid().ToString()
    };

    private static string Base64Url(string text) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(text)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static Dictionary<string, string> ParseForm(string body) =>
        body.Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Split('=', 2))
            .ToDictionary(part => Uri.UnescapeDataString(part[0].Replace('+', ' ')),
                part => part.Length > 1 ? Uri.UnescapeDataString(part[1].Replace('+', ' ')) : "");

    private static HttpResponseMessage Json(HttpStatusCode status, JsonObject body) => new(status)
    {
        Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
    };
}

/// <summary>
/// Test-only token cache persisting serialized MSAL state in memory; sharing one instance between application
/// instances emulates a restart that reuses the protected cache.
/// </summary>
internal sealed class MemoryTokenCache : IOneDriveTokenCache
{
    public byte[]? Data { get; private set; }

    public Exception? RegistrationFailure { get; set; }

    public Task RegisterAsync(ITokenCache cache, CancellationToken cancellationToken)
    {
        if (RegistrationFailure is not null)
            throw RegistrationFailure;
        cache.SetBeforeAccess(args => args.TokenCache.DeserializeMsalV3(Data));
        cache.SetAfterAccess(args =>
        {
            if (args.HasStateChanged)
                Data = args.TokenCache.SerializeMsalV3();
        });
        return Task.CompletedTask;
    }
}
