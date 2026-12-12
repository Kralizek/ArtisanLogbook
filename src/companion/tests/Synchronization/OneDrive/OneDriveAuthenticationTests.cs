using ArtisanLogbook.RemoteStorage.OneDrive;

using NUnit.Framework;

namespace Tests.OneDrive;

/// <summary>Exercises the real MSAL public client against an emulated personal-account identity endpoint.</summary>
[TestFixture]
public sealed class OneDriveAuthenticationTests
{
    private FakeIdentity _identity = null!;
    private MemoryTokenCache _cache = null!;

    [SetUp]
    public void SetUp()
    {
        _identity = new FakeIdentity();
        _cache = new MemoryTokenCache();
    }

    [TearDown]
    public void TearDown() => _identity.Dispose();

    private Task<OneDriveAuthentication> CreateAsync(string? clientId = null) =>
        OneDriveAuthentication.CreateAsync(clientId ?? _identity.ClientId, _cache, _identity.Options, CancellationToken.None);

    private async Task<OneDriveAccount> SignInAsync(OneDriveAuthentication authentication,
        OneDriveAccessMode mode = OneDriveAccessMode.AppFolder)
    {
        List<string> prompts = [];
        OneDriveAccount account = await authentication.SignInWithDeviceCodeAsync(mode, (message, _) =>
        {
            prompts.Add(message);
            return Task.CompletedTask;
        }, CancellationToken.None);
        Assert.That(prompts.Single(), Does.Contain("TESTCODE"));
        return account;
    }

    [Test]
    public async Task ExplicitSignInIsFollowedBySilentAcquisitionAfterRestart()
    {
        OneDriveAccount account = await SignInAsync(await CreateAsync());
        Assert.That(account.Username, Is.EqualTo(_identity.Username));
        Assert.That(account.AccountId, Is.EqualTo($"{_identity.UserObjectId}.{FakeIdentity.ConsumersTenant}"));
        Assert.That(_identity.RequestedScopes, Has.All.Contain("Files.ReadWrite.AppFolder"));
        Assert.That(_identity.RequestedScopes, Has.None.Contain("Files.ReadWrite ").And.None.Contain("Files.ReadWrite.All"));

        // A new application instance over the same protected cache: no device code, no network round trip.
        OneDriveAuthentication restarted = await CreateAsync();
        int requests = _identity.DeviceCodeRequests;
        string token = await restarted.ForAccount(account.AccountId, OneDriveAccessMode.AppFolder).GetAccessTokenAsync(false, CancellationToken.None);
        Assert.That(_identity.IssuedTokens, Does.Contain(token));
        Assert.That(_identity.DeviceCodeRequests, Is.EqualTo(requests));
        Assert.That(_identity.RefreshGrants, Is.Zero);
    }

    private IEnumerable<string> FileScopesRequested() =>
        _identity.RequestedScopes.SelectMany(scope => scope.Split(' ')).Where(scope => scope.StartsWith("Files.", StringComparison.Ordinal));

    [Test]
    public void EachModeRequestsExactlyOneFilePermission()
    {
        Assert.That(OneDriveAuthentication.ScopesFor(OneDriveAccessMode.AppFolder), Is.EqualTo(new[] { "Files.ReadWrite.AppFolder" }));
        Assert.That(OneDriveAuthentication.ScopesFor(OneDriveAccessMode.FullDrive), Is.EqualTo(new[] { "Files.ReadWrite" }));
        Assert.Throws<ArgumentOutOfRangeException>(() => OneDriveAuthentication.ScopesFor((OneDriveAccessMode)7));
    }

    [Test]
    public async Task FullDriveSignInRequestsOnlyFilesReadWriteAndRenewsWithTheSameScope()
    {
        _identity.ExpiresIn = 60;
        OneDriveAccount account = await SignInAsync(await CreateAsync(), OneDriveAccessMode.FullDrive);
        await (await CreateAsync()).ForAccount(account.AccountId, OneDriveAccessMode.FullDrive)
            .GetAccessTokenAsync(false, CancellationToken.None);
        Assert.That(_identity.RefreshGrants, Is.EqualTo(1));
        Assert.That(FileScopesRequested(), Is.Not.Empty.And.All.EqualTo("Files.ReadWrite"),
            "Neither the app-folder permission nor Files.ReadWrite.All is requested alongside it.");
    }

    [Test]
    public async Task SilentAcquisitionUsesThePersistedModeAndNeverEscalates()
    {
        _identity.ExpiresIn = 60;
        OneDriveAccount account = await SignInAsync(await CreateAsync());
        OneDriveAuthentication restarted = await CreateAsync();
        int deviceCodes = _identity.DeviceCodeRequests;

        await restarted.ForAccount(account.AccountId, OneDriveAccessMode.AppFolder).GetAccessTokenAsync(false, CancellationToken.None);
        Assert.That(FileScopesRequested(), Has.All.EqualTo("Files.ReadWrite.AppFolder"));

        // A broader mode that was never consented requires explicit sign-in; it is not obtained silently.
        OneDriveException error = Assert.ThrowsAsync<OneDriveException>(() => restarted
            .ForAccount(account.AccountId, OneDriveAccessMode.FullDrive).GetAccessTokenAsync(false, CancellationToken.None))!;
        Assert.That(error.Failure, Is.EqualTo(OneDriveFailure.AuthenticationRequired));
        Assert.That(_identity.DeviceCodeRequests, Is.EqualTo(deviceCodes));
        Assert.That(_identity.Consents, Has.None.EndsWith(" Files.ReadWrite"));
    }

    [Test]
    public async Task AnExpiringTokenIsRenewedSilentlyWithTheRefreshToken()
    {
        _identity.ExpiresIn = 60;
        OneDriveAccount account = await SignInAsync(await CreateAsync());
        IOneDriveAccessTokenSource tokens = (await CreateAsync()).ForAccount(account.AccountId, OneDriveAccessMode.AppFolder);
        string renewed = await tokens.GetAccessTokenAsync(false, CancellationToken.None);
        Assert.That(_identity.RefreshGrants, Is.EqualTo(1));
        Assert.That(renewed, Is.EqualTo("access-2"));

        _identity.ExpiresIn = 3600;
        Assert.That(await tokens.GetAccessTokenAsync(true, CancellationToken.None), Is.EqualTo("access-3"),
            "A rejected token is replaced by a forced refresh.");
    }

    [Test]
    public async Task RevokedConsentRequiresInteractionInsteadOfPrompting()
    {
        _identity.ExpiresIn = 60;
        OneDriveAccount account = await SignInAsync(await CreateAsync());
        _identity.RefreshError = "invalid_grant";
        int deviceCodes = _identity.DeviceCodeRequests;
        OneDriveException error = Assert.ThrowsAsync<OneDriveException>(() =>
            CreateAsync().ContinueWith(task => task.Result.ForAccount(account.AccountId, OneDriveAccessMode.AppFolder)
                .GetAccessTokenAsync(false, CancellationToken.None)).Unwrap())!;
        Assert.That(error.Failure, Is.EqualTo(OneDriveFailure.AuthenticationRequired));
        Assert.That(error.Message, Does.Contain("sync onedrive login"));
        Assert.That(_identity.DeviceCodeRequests, Is.EqualTo(deviceCodes), "Silent acquisition never starts an interactive flow.");
    }

    [Test]
    public async Task SilentAcquisitionNeverSubstitutesAnotherCachedAccount()
    {
        OneDriveAuthentication authentication = await CreateAsync();
        OneDriveAccount first = await SignInAsync(authentication);
        _identity.UserObjectId = "00000000-0000-0000-aaaa-000000000002";
        _identity.Username = "other@example.test";
        OneDriveAccount second = await SignInAsync(authentication);
        Assert.That((await authentication.GetCachedAccountsAsync()).Select(account => account.AccountId),
            Is.EquivalentTo(new[] { first.AccountId, second.AccountId }));

        Assert.That(await authentication.RemoveAccountAsync(first.AccountId), Is.True);
        OneDriveException error = Assert.ThrowsAsync<OneDriveException>(
            () => authentication.ForAccount(first.AccountId, OneDriveAccessMode.AppFolder).GetAccessTokenAsync(false, CancellationToken.None))!;
        Assert.That(error.Failure, Is.EqualTo(OneDriveFailure.AuthenticationRequired));

        Assert.That(await authentication.SignOutAsync(), Is.EqualTo(1));
        Assert.That(await (await CreateAsync()).GetCachedAccountsAsync(), Is.Empty);
    }

    [Test]
    public async Task AnotherApplicationCannotUseTheCachedSignIn()
    {
        OneDriveAccount account = await SignInAsync(await CreateAsync());
        OneDriveAuthentication other = await CreateAsync("99999999-2222-3333-4444-555555555555");
        Assert.That(await other.GetCachedAccountsAsync(), Is.Empty);
        Assert.That(Assert.ThrowsAsync<OneDriveException>(
            () => other.ForAccount(account.AccountId, OneDriveAccessMode.AppFolder).GetAccessTokenAsync(false, CancellationToken.None))!.Failure,
            Is.EqualTo(OneDriveFailure.AuthenticationRequired));
    }

    [Test]
    public void UnavailableSecureStorageFailsBeforeAnyCredentialIsAcquired()
    {
        _cache.RegistrationFailure = new OneDriveException(OneDriveFailure.SecureStorageUnavailable, "No keyring.");
        Assert.That(Assert.ThrowsAsync<OneDriveException>(() => CreateAsync())!.Failure,
            Is.EqualTo(OneDriveFailure.SecureStorageUnavailable));
        Assert.That(_identity.DeviceCodeRequests, Is.Zero);
        Assert.That(_cache.Data, Is.Null);
    }

    [Test]
    public async Task ThePlatformCacheEitherVerifiesProtectionOrRefusesWithoutWritingCredentials()
    {
        string directory = Path.Combine(Path.GetTempPath(), "ArtisanLogbook.OneDrive.Cache.Tests", Guid.NewGuid().ToString("N"));
        try
        {
            OneDriveTokenCache cache = new(directory);
            try
            {
                await OneDriveAuthentication.CreateAsync(_identity.ClientId, cache, _identity.Options, CancellationToken.None);
            }
            catch (OneDriveException exception)
            {
                // Typical for headless Linux without an unlocked Secret Service keyring: no plaintext fallback exists.
                Assert.That(exception.Failure, Is.EqualTo(OneDriveFailure.SecureStorageUnavailable));
                foreach (string file in Directory.Exists(directory) ? Directory.GetFiles(directory, "*", SearchOption.AllDirectories) : [])
                    Assert.That(new FileInfo(file).Length, Is.Zero, file);
            }
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public void ClientIdsMustBeGuids() =>
        Assert.ThrowsAsync<ArgumentException>(() => CreateAsync("not-a-guid"));
}
