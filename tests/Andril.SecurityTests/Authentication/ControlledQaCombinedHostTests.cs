using System.Net;
using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using Andril.API.Authentication;
using Andril.API.Authorization.Economy;
using Andril.API.Extensions;
using Andril.Common.Accounts;
using Andril.Common.Accounts.Lifecycle;
using Andril.Common.Accounts.Onboarding;
using Andril.Common.Accounts.Privacy;
using Andril.Common.Accounts.Profiles;
using Andril.Common.Accounts.StarterModules;
using Andril.Economy.VirtualGifts;
using Andril.Economy.Wallet;
using Andril.Persistence.Accounts;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Economy;
using Andril.Persistence.Repositories.Economy.Authority;
using Andril.Shared.Authentication;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace Andril.SecurityTests.Authentication;

public sealed class ControlledQaCombinedHostTests
{
    private static readonly HashSet<string> Verbs = ["get", "post", "put", "patch", "delete"];
    private static string Canonical(string path) => Regex.Replace("/" + path.TrimStart('/'), @"\{([^}:]+):[^}]+\}", "{$1}").TrimEnd('/');

    [Fact]
    public async Task CombinedQaHostEnablesAllEligibleOperationsAndExcludesRejectedTransports()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();

        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ControlledQa:CombinedHost"] = "true",
            ["FinancialAuthority:ControlledQaWalletRead"] = "true",
            ["ConnectionStrings:AndrilAccounts"] = "Host=localhost;Port=5432;Database=andril_test;Username=postgres;Password=postgres"
        });

        builder.Services.AddControllers();
        builder.Services.AddM2RuntimeOpenApi();
        builder.Services.AddAuthentication("test")
            .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>("test", _ => { });
        builder.Services.AddAuthorization();

        // Register required domain dependencies with mock test fixtures
        builder.Services.AddSingleton<ICurrentUser>(new TestCurrentUser());
        builder.Services.AddSingleton<IOnboardingIdentity>(new TestOnboardingIdentity());
        builder.Services.AddSingleton<IAccountService>(new TestAccountService());
        builder.Services.AddSingleton<IPrivateProfileService>(new TestPrivateProfileService());
        builder.Services.AddSingleton<IProfileLocationRepository>(new TestProfileLocationRepository());
        builder.Services.AddSingleton<IUserPrivacySettingsService>(new TestUserPrivacySettingsService());
        builder.Services.AddSingleton<IDisplayNameAvailabilityService>(new TestDisplayNameAvailabilityService());
        builder.Services.AddSingleton<IModuleWelcomeService>(new TestModuleWelcomeService());
        builder.Services.AddSingleton<IProfileSetupService>(new TestProfileSetupService());
        builder.Services.AddSingleton<IAdditionalProfilePhotoRepository>(new TestAdditionalProfilePhotoRepository());
        builder.Services.AddSingleton<IProfileImageInspector>(new TestApprovedProfileImageInspector());
        builder.Services.AddSingleton<IVirtualGiftCatalog, ConfiguredVirtualGiftCatalog>();
        builder.Services.AddSingleton<TimeProvider>(TimeProvider.System);
        builder.Services.AddSingleton<IProviderCurrentSessionReader>(new TestProviderCurrentSessionReader(true));
        builder.Services.AddDbContext<AccountsDbContext>(opt =>
            opt.UseNpgsql("Host=127.0.0.1;Port=65534;Database=qa_test;Username=test;Timeout=1"));

        // Add combined host services
        builder.Services.AddControlledQaCombinedHost(builder.Configuration, true);

        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllers();
        app.MapControlledQaCombinedHost();
        app.MapOpenApi();

        await app.StartAsync();
        using var client = app.GetTestClient();

        // 1. Verify OpenAPI response
        var openApiResponse = await client.GetAsync("/openapi/v1.json");
        Assert.Equal(HttpStatusCode.OK, openApiResponse.StatusCode);
        using var document = JsonDocument.Parse(await openApiResponse.Content.ReadAsStringAsync());
        var paths = document.RootElement.GetProperty("paths");

        var allDescribed = paths.EnumerateObject().SelectMany(p => p.Value.EnumerateObject()
            .Where(v => Verbs.Contains(v.Name)).Select(v => v.Name.ToUpperInvariant() + " " + Canonical(p.Name))).Order().ToArray();

        // 2. Verify rejected legacy financial transports are NOT registered
        Assert.DoesNotContain(allDescribed, r => r.Contains("/economy/wallet/transfer"));
        Assert.DoesNotContain(allDescribed, r => r.Contains("/economy/gifts/send"));

        // 3. Verify Newly Integrated Operations exist in described routes
        Assert.Contains("GET /api/v1/account/locations", allDescribed);
        Assert.Contains("GET /api/v1/account/profiles/{module}/location", allDescribed);
        Assert.Contains("PUT /api/v1/account/profiles/{module}/location", allDescribed);
        Assert.Contains("DELETE /api/v1/account/profiles/{module}/location", allDescribed);
        Assert.Contains("GET /api/v1/account/privacy", allDescribed);
        Assert.Contains("PUT /api/v1/account/privacy", allDescribed);
        Assert.Contains("GET /api/v1/account/profiles/{module}/display-name/availability", allDescribed);
        Assert.Contains("GET /api/v1/account/welcome/{module}", allDescribed);
        Assert.Contains("POST /api/v1/account/welcome/{module}/get-started", allDescribed);
        Assert.Contains("GET /api/v1/account/profiles/{module}/setup-status", allDescribed);
        Assert.Contains("POST /api/v1/account/profiles/{module}/submit", allDescribed);
        Assert.Contains("GET /api/v1/economy/gifts/catalog", allDescribed);

        // 4. Verify Lifecycle endpoints (4 operations)
        Assert.Contains("GET /api/v1/account/lifecycle", allDescribed);
        Assert.Contains("POST /api/v1/account/lifecycle/deactivate", allDescribed);
        Assert.Contains("POST /api/v1/account/lifecycle/reactivate", allDescribed);
        Assert.Contains("POST /api/v1/account/lifecycle/delete", allDescribed);

        // 5. Verify Financial endpoints (14 operations)
        Assert.Contains("GET /api/v1/economy/wallet", allDescribed);
        Assert.Contains("GET /api/v1/economy/wallet/history", allDescribed);
        Assert.Contains("POST /api/v1/economy/modules/{module}/transfers", allDescribed);
        Assert.Contains("POST /api/v1/economy/modules/{module}/gifts", allDescribed);
        Assert.Contains("GET /api/v1/economy/modules/{module}/transactions", allDescribed);
        Assert.Contains("GET /api/v1/economy/purchases", allDescribed);
        Assert.Contains("POST /api/v1/economy/purchases", allDescribed);
        Assert.Contains("GET /api/v1/economy/premium/catalogue", allDescribed);
        Assert.Contains("GET /api/v1/economy/premium", allDescribed);

        // 6. Execute actual live HTTP verification against endpoints
        // A. Locations Catalog
        var locationsResp = await client.GetAsync("/api/v1/account/locations");
        Assert.Equal(HttpStatusCode.OK, locationsResp.StatusCode);
        var locationsBody = await locationsResp.Content.ReadAsStringAsync();
        Assert.Contains("Colombo", locationsBody);

        // B. Virtual Gifts Catalog
        var giftsResp = await client.GetAsync("/api/v1/economy/gifts/catalog");
        Assert.Equal(HttpStatusCode.OK, giftsResp.StatusCode);
        var giftsBody = await giftsResp.Content.ReadAsStringAsync();
        Assert.Contains("gift_spark", giftsBody);
        Assert.Contains("Spark", giftsBody);

        // C. Display Name Availability
        var nameResp = await client.GetAsync("/api/v1/account/profiles/learning/display-name/availability?name=ValidName");
        Assert.Equal(HttpStatusCode.OK, nameResp.StatusCode);

        // D. Module Welcome
        var welcomeResp = await client.GetAsync("/api/v1/account/welcome/learning");
        Assert.Equal(HttpStatusCode.OK, welcomeResp.StatusCode);

        // E. Privacy Settings
        var privacyResp = await client.GetAsync("/api/v1/account/privacy");
        Assert.Equal(HttpStatusCode.OK, privacyResp.StatusCode);

        // F. Additional Profile Photos (5 operations) with approved inspector
        var slotsResp = await client.GetAsync("/api/v1/account/profiles/learning/photos/additional");
        Assert.Equal(HttpStatusCode.OK, slotsResp.StatusCode);
        var slotsBody = await slotsResp.Content.ReadAsStringAsync();
        Assert.Contains("capacity\":3", slotsBody);

        var slot1Resp = await client.GetAsync("/api/v1/account/profiles/learning/photos/additional/1");
        Assert.Equal(HttpStatusCode.OK, slot1Resp.StatusCode);

        var validJpeg = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01, 0x01, 0x01, 0x00, 0x60, 0x00, 0x60, 0x00, 0x00, 0xFF, 0xD9 };
        using var uploadContent = new ByteArrayContent(validJpeg);
        uploadContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/jpeg");
        var uploadSlotResp = await client.PostAsync("/api/v1/account/profiles/learning/photos/additional/1", uploadContent);
        Assert.Equal(HttpStatusCode.OK, uploadSlotResp.StatusCode);

        var slot1ContentResp = await client.GetAsync("/api/v1/account/profiles/learning/photos/additional/1/content");
        Assert.Equal(HttpStatusCode.OK, slot1ContentResp.StatusCode);
        Assert.Equal("image/jpeg", slot1ContentResp.Content.Headers.ContentType?.MediaType);
        Assert.True(slot1ContentResp.Headers.CacheControl?.Private);
        Assert.True(slot1ContentResp.Headers.CacheControl?.NoStore);
        Assert.Equal("nosniff", Assert.Single(slot1ContentResp.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal([0x42, .. validJpeg], await slot1ContentResp.Content.ReadAsByteArrayAsync());

        var deleteSlotResp = await client.DeleteAsync("/api/v1/account/profiles/learning/photos/additional/1");
        Assert.Equal(HttpStatusCode.NoContent, deleteSlotResp.StatusCode);

        // G. Profile Setup compatibility routes
        var setupResp = await client.GetAsync("/api/v1/account/profiles/learning/setup");
        Assert.Equal(HttpStatusCode.OK, setupResp.StatusCode);

        var setupStatusResp = await client.GetAsync("/api/v1/account/profiles/learning/setup-status");
        Assert.Equal(HttpStatusCode.OK, setupStatusResp.StatusCode);
    }

    [Fact]
    public async Task CombinedQaHost_FailsClosed_WhenPhotoProcessorIsUnavailable()
    {
        var photoRepo = new TestAdditionalProfilePhotoRepository();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();

        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ControlledQa:CombinedHost"] = "true",
            ["ConnectionStrings:AndrilAccounts"] = "Host=localhost;Port=5432;Database=andril_test;Username=postgres;Password=postgres"
        });

        builder.Services.AddAuthentication("test")
            .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>("test", _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton<ICurrentUser>(new TestCurrentUser());
        builder.Services.AddSingleton<IOnboardingIdentity>(new TestOnboardingIdentity());
        builder.Services.AddSingleton<IAccountService>(new TestAccountService());
        builder.Services.AddSingleton<IPrivateProfileService>(new TestPrivateProfileService());
        builder.Services.AddSingleton<IProfileLocationRepository>(new TestProfileLocationRepository());
        builder.Services.AddSingleton<IUserPrivacySettingsService>(new TestUserPrivacySettingsService());
        builder.Services.AddSingleton<IDisplayNameAvailabilityService>(new TestDisplayNameAvailabilityService());
        builder.Services.AddSingleton<IModuleWelcomeService>(new TestModuleWelcomeService());
        builder.Services.AddSingleton<IProfileSetupService>(new TestProfileSetupService());
        builder.Services.AddSingleton<IAdditionalProfilePhotoRepository>(photoRepo);
        builder.Services.AddSingleton<TimeProvider>(TimeProvider.System);
        builder.Services.AddDbContext<AccountsDbContext>(opt =>
            opt.UseNpgsql("Host=127.0.0.1;Port=65534;Database=qa_test;Username=test;Timeout=1"));

        // Do NOT register an approved IProfileImageInspector: UnavailableProfilePhotos must fail closed
        builder.Services.AddControlledQaCombinedHost(builder.Configuration, true);

        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControlledQaCombinedHost();

        await app.StartAsync();
        using var client = app.GetTestClient();

        using var upload = new ByteArrayContent([0xFF, 0xD8, 0xFF, 0xD9]);
        var postResp = await client.PostAsync("/api/v1/account/profiles/learning/photos/additional/1", upload);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, postResp.StatusCode);
        Assert.True(postResp.Headers.CacheControl?.NoStore);
        Assert.Empty(await photoRepo.GetByProfileIdAsync(Guid.Empty));

        var contentResp = await client.GetAsync("/api/v1/account/profiles/learning/photos/additional/1/content");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, contentResp.StatusCode);
        Assert.True(contentResp.Headers.CacheControl?.NoStore);
    }

    [Fact]
    public async Task CombinedQaHost_RemainsInactive_InProductionEnvironment()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();

        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ControlledQa:CombinedHost"] = "true"
        });

        builder.Services.AddAuthorization();
        builder.Services.AddControlledQaCombinedHost(builder.Configuration, isDevelopment: false);

        await using var app = builder.Build();
        app.MapControlledQaCombinedHost();

        var endpoints = ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>().ToArray();
        Assert.Empty(endpoints);
    }

    [Fact]
    public async Task LiveAccountOwnerLifecycleAuthority_FailsClosed_WhenSessionReaderIsUnavailableOrInvalid()
    {
        var user = new TestCurrentUser();
        var onboarding = new TestOnboardingIdentity();
        var contextAccessor = new HttpContextAccessor();

        // 1. Reader is null -> Denied
        var authWithoutReader = new LiveAccountOwnerLifecycleAuthority(user, onboarding, contextAccessor, null);
        var res1 = await authWithoutReader.ReadAsync(user.UserId!.Value, Guid.NewGuid(), AccountOwnerOperation.Deactivate, default);
        Assert.Equal(AccountOwnerAuthorityOutcome.Denied, res1.Outcome);

        // 2. Reader returns Invalid -> Denied
        var invalidReader = new TestProviderCurrentSessionReader(isValid: false);
        var authWithInvalid = new LiveAccountOwnerLifecycleAuthority(user, onboarding, contextAccessor, invalidReader);
        var res2 = await authWithInvalid.ReadAsync(user.UserId!.Value, Guid.NewGuid(), AccountOwnerOperation.Deactivate, default);
        Assert.Equal(AccountOwnerAuthorityOutcome.Denied, res2.Outcome);

        // 3. Duplicate session_id claims -> Denied
        var dupContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([
                new Claim("session_id", Guid.NewGuid().ToString()),
                new Claim("session_id", Guid.NewGuid().ToString())
            ], "test"))
        };
        var authDupSession = new LiveAccountOwnerLifecycleAuthority(
            user, onboarding, new HttpContextAccessor { HttpContext = dupContext }, new TestProviderCurrentSessionReader(true));
        var resDup = await authDupSession.ReadAsync(user.UserId!.Value, Guid.NewGuid(), AccountOwnerOperation.Deactivate, default);
        Assert.Equal(AccountOwnerAuthorityOutcome.Denied, resDup.Outcome);

        // 4. Expired upstream ValidUntil -> Denied
        var validSession = Guid.NewGuid();
        var validContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([
                new Claim("session_id", validSession.ToString()),
                new Claim("exp", DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds().ToString())
            ], "test"))
        };
        var validAccessor = new HttpContextAccessor { HttpContext = validContext };
        var expiredUpstreamReader = new TestProviderCurrentSessionReader(isValid: true, validUntilOffset: TimeSpan.FromMinutes(-1));
        var authExpiredUpstream = new LiveAccountOwnerLifecycleAuthority(user, onboarding, validAccessor, expiredUpstreamReader);
        var resExpiredUpstream = await authExpiredUpstream.ReadAsync(user.UserId!.Value, Guid.NewGuid(), AccountOwnerOperation.Deactivate, default);
        Assert.Equal(AccountOwnerAuthorityOutcome.Denied, resExpiredUpstream.Outcome);

        // 5. Expired token exp claim -> Denied
        var expiredTokenContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([
                new Claim("session_id", validSession.ToString()),
                new Claim("exp", DateTimeOffset.UtcNow.AddMinutes(-1).ToUnixTimeSeconds().ToString())
            ], "test"))
        };
        var authExpiredToken = new LiveAccountOwnerLifecycleAuthority(
            user, onboarding, new HttpContextAccessor { HttpContext = expiredTokenContext }, new TestProviderCurrentSessionReader(true));
        var resExpiredToken = await authExpiredToken.ReadAsync(user.UserId!.Value, Guid.NewGuid(), AccountOwnerOperation.Deactivate, default);
        Assert.Equal(AccountOwnerAuthorityOutcome.Denied, resExpiredToken.Outcome);

        // 6. Valid reader and context session claim -> Satisfied
        validAccessor.HttpContext = validContext;
        var validReader = new TestProviderCurrentSessionReader(isValid: true);
        var authValid = new LiveAccountOwnerLifecycleAuthority(user, onboarding, validAccessor, validReader);
        var res3 = await authValid.ReadAsync(user.UserId!.Value, Guid.NewGuid(), AccountOwnerOperation.Deactivate, default);
        Assert.Equal(AccountOwnerAuthorityOutcome.Satisfied, res3.Outcome);
        Assert.Equal(validSession, res3.CurrentVersion);
    }

    private sealed class TestApprovedProfileImageInspector : IProfileImageInspector
    {
        public bool IsApprovedAndConfigured => true;

        public Task<SafeProfileImage> InspectAsync(byte[] bytes, CancellationToken cancellationToken) =>
            Task.FromResult(new SafeProfileImage([0x42, .. bytes], "image/jpeg", 300, 300));
    }

    private sealed class TestProviderCurrentSessionReader(bool isValid = true, TimeSpan? validUntilOffset = null) : IProviderCurrentSessionReader
    {
        public Task<ProviderCurrentSession> ReadAsync(Guid subject, Guid session, CancellationToken token) =>
            Task.FromResult(new ProviderCurrentSession(subject, session, isValid,
                DateTimeOffset.UtcNow.Add(validUntilOffset ?? TimeSpan.FromMinutes(5)), "checkpoint"));
    }

    private sealed class TestAuthHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, System.Text.Encodings.Web.UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var identity = new ClaimsIdentity([
                new Claim(ClaimTypes.NameIdentifier, TestCurrentUser.FixedSubject.ToString()),
                new Claim("sub", TestCurrentUser.FixedSubject.ToString()),
                new Claim("session_id", Guid.NewGuid().ToString())
            ], "test");
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), "test")));
        }
    }

    private sealed class TestCurrentUser : ICurrentUser
    {
        internal static readonly Guid FixedSubject = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
        public Guid? UserId { get; } = FixedSubject;
        public bool IsAuthenticated => true;
    }

    private sealed class TestOnboardingIdentity : IOnboardingIdentity
    {
        public bool IsConfirmedFor(Guid subject) => true;
    }

    private sealed class TestAccountService : IAccountService
    {
        private static readonly Guid FixedAccountId = Guid.Parse("11111111-2222-3333-4444-555555555555");
        public Task<AccountDto?> GetMeAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<AccountDto?>(new AccountDto(FixedAccountId, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
        public Task<AccountDto> InitializeAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new AccountDto(FixedAccountId, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
    }

    private sealed class TestPrivateProfileService : IPrivateProfileService
    {
        private static readonly Guid FixedProfileId = Guid.Parse("66666666-7777-8888-9999-000000000000");
        public Task<PrivateProfileDto> CreateAsync(string module, CancellationToken cancellationToken = default) =>
            Task.FromResult(new PrivateProfileDto(FixedProfileId, module, DateTimeOffset.UtcNow) { DisplayName = "Tester" });
        public Task<PrivateProfileDto> GetAsync(string module, CancellationToken cancellationToken = default) =>
            Task.FromResult(new PrivateProfileDto(FixedProfileId, module, DateTimeOffset.UtcNow) { DisplayName = "Tester" });
        public Task<PrivateProfileDto> UpdateAsync(string module, ProfileEdit edit, CancellationToken cancellationToken = default) =>
            Task.FromResult(new PrivateProfileDto(FixedProfileId, module, DateTimeOffset.UtcNow) { DisplayName = edit.DisplayName, Bio = edit.Bio, Visibility = edit.Visibility });
        public Task<T> WithAuthorizedProfileAsync<T>(string module, Func<PrivateProfileDto, Task<T>> action, CancellationToken cancellationToken = default) =>
            action(new PrivateProfileDto(FixedProfileId, module, DateTimeOffset.UtcNow) { DisplayName = "Tester" });
    }

    private sealed class TestProfileLocationRepository : IProfileLocationRepository
    {
        public Task<ProfileLocationRecord?> GetByProfileIdAsync(Guid profileId, CancellationToken cancellationToken = default) =>
            Task.FromResult<ProfileLocationRecord?>(ProfileLocationRecord.Create(profileId, Guid.Parse("11111111-2222-3333-4444-555555555555"), "learning", "Colombo", "Western", DateTimeOffset.UtcNow));
        public Task<ProfileLocationRecord?> GetByAccountAndModuleAsync(Guid accountId, string module, CancellationToken cancellationToken = default) =>
            Task.FromResult<ProfileLocationRecord?>(ProfileLocationRecord.Create(Guid.Parse("66666666-7777-8888-9999-000000000000"), accountId, module, "Colombo", "Western", DateTimeOffset.UtcNow));
        public Task<ProfileLocationRecord> UpsertAsync(ProfileLocationRecord record, CancellationToken cancellationToken = default) =>
            Task.FromResult(record);
        public Task<bool> DeleteByProfileIdAsync(Guid profileId, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);
    }

    private sealed class TestUserPrivacySettingsService : IUserPrivacySettingsService
    {
        public Task<UserPrivacySettingsDto> GetMyPrivacySettingsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new UserPrivacySettingsDto(Guid.NewGuid(), "public", false, "everyone", true, true, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
        public Task<UserPrivacySettingsDto> UpdateMyPrivacySettingsAsync(UpdatePrivacySettingsRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new UserPrivacySettingsDto(Guid.NewGuid(), request.ProfileDiscoverability, request.GhostModeEnabled, request.DirectMessagingPolicy, request.AllowFriendRequests, request.ShowActiveModule, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
    }

    private sealed class TestDisplayNameAvailabilityService : IDisplayNameAvailabilityService
    {
        public Task<DisplayNameAvailabilityResponse> CheckAvailabilityAsync(string module, string? displayName, CancellationToken cancellationToken = default) =>
            Task.FromResult(new DisplayNameAvailabilityResponse(true, displayName ?? "tester", null));
    }

    private sealed class TestModuleWelcomeService : IModuleWelcomeService
    {
        public Task<ModuleWelcomeStatusDto> GetWelcomeStatusAsync(string module, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ModuleWelcomeStatusDto(module, "Welcome", "Welcome to module", true, null, true, "ready", false, false, true));
        public Task<ModuleWelcomeGetStartedResponse> GetStartedAsync(string module, ModuleWelcomeGetStartedRequest? request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ModuleWelcomeGetStartedResponse(module, true, "/profile-setup", "ready", null));
    }

    private sealed class TestProfileSetupService : IProfileSetupService
    {
        public Task<ProfileSetupStatusDto> GetSetupStatusAsync(string module, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ProfileSetupStatusDto(module, true, Guid.NewGuid(), "Tester", true, true, 0, true, "Colombo", "complete", true, "/preferences"));
        public Task<ProfileSetupSubmissionResponse> SubmitProfileAsync(string module, ProfileSetupSubmissionRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ProfileSetupSubmissionResponse(Guid.NewGuid(), module, request.DisplayName, request.Bio, request.LocationCity, request.LocationRegion, true, 0, "complete", "/preferences", new PreferencesHandoffDto(module, "M2", "/preferences", true, false, "Ready")));
    }

    private sealed class TestAdditionalProfilePhotoRepository : IAdditionalProfilePhotoRepository
    {
        private readonly List<AdditionalProfilePhotoRecord> _photos = [];
        public Task<IReadOnlyList<AdditionalProfilePhotoRecord>> GetByProfileIdAsync(Guid profileId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AdditionalProfilePhotoRecord>>(_photos.Where(p => p.ProfileId == profileId).ToList());
        public Task<AdditionalProfilePhotoRecord?> GetByProfileAndSlotAsync(Guid profileId, int slotIndex, CancellationToken cancellationToken = default) =>
            Task.FromResult(_photos.FirstOrDefault(p => p.ProfileId == profileId && p.SlotIndex == slotIndex));
        public Task<AdditionalProfilePhotoRecord> UpsertSlotPhotoAsync(AdditionalProfilePhotoRecord record, CancellationToken cancellationToken = default)
        {
            _photos.RemoveAll(p => p.ProfileId == record.ProfileId && p.SlotIndex == record.SlotIndex);
            _photos.Add(record);
            return Task.FromResult(record);
        }
        public Task<bool> DeleteSlotPhotoAsync(Guid profileId, int slotIndex, CancellationToken cancellationToken = default)
        {
            var removed = _photos.RemoveAll(p => p.ProfileId == profileId && p.SlotIndex == slotIndex);
            return Task.FromResult(removed > 0);
        }
    }

    [Fact]
    public async Task LiveFinancialAuthority_UserInitiatedMutation_FailsClosed_WhenPolicyCatalogIsUnavailable()
    {
        var user = new TestCurrentUser();
        var subject = user.UserId!.Value;
        var session = Guid.NewGuid();
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Path = "/api/v1/economy/purchases";
        httpContext.Request.Headers.Authorization = "Bearer valid.jwt.token";
        httpContext.User = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("sub", subject.ToString()),
            new Claim("session_id", session.ToString()),
            new Claim("exp", DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds().ToString())
        ], "test"));
        var authority = new LiveFinancialAuthority(
            user, new TestOnboardingIdentity(), new HttpContextAccessor { HttpContext = httpContext },
            new StubSupabaseUserVerifier(), new StubProviderSessionReader(),
            new ConfiguredVirtualGiftCatalog(), policyCatalog: null);

        await using var connection = new Npgsql.NpgsqlConnection("Host=127.0.0.1;Port=65534;Database=qa;Username=test");
        var error = await Assert.ThrowsAsync<FinancialContractException>(() =>
            authority.RequirePurchaseAsync(Guid.NewGuid(), userInitiated: true, connection,
                new StubDbTransaction(connection), CancellationToken.None));
        Assert.Equal("policy_contract", error.Code);
    }

    private sealed class StubSupabaseUserVerifier : ISupabaseUserVerifier
    {
        public Task<SupabaseUserVerification> VerifyAsync(Guid expectedSubject, string accessToken, CancellationToken ct) =>
            Task.FromResult(SupabaseUserVerification.Confirmed);
    }

    private sealed class StubProviderSessionReader : IProviderCurrentSessionReader
    {
        public Task<ProviderCurrentSession> ReadAsync(Guid subject, Guid session, CancellationToken ct) =>
            Task.FromResult(new ProviderCurrentSession(subject, session, true, DateTimeOffset.UtcNow.AddMinutes(5), "chk"));
    }

    private sealed class StubDbTransaction(System.Data.Common.DbConnection connection) : System.Data.Common.DbTransaction
    {
        public override System.Data.IsolationLevel IsolationLevel => System.Data.IsolationLevel.ReadCommitted;
        protected override System.Data.Common.DbConnection? DbConnection => connection;
        public override void Commit() { }
        public override void Rollback() { }
    }
}
