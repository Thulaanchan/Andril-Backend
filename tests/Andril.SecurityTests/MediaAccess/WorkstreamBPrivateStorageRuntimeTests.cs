using System.Data;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Andril.API.Configuration;
using Andril.API.Extensions;
using Andril.API.Integrations.Hobbies;
using Andril.API.Integrations.Storage;
using Andril.Common.Accounts;
using Andril.Common.Accounts.Onboarding;
using Andril.Common.Accounts.Profiles;
using Andril.Common.DTOs;
using Andril.Common.Interfaces;
using Andril.Hobbies.Interfaces;
using Andril.Hobbies.Map.Contributions;
using Andril.Persistence.DbContexts;
using Andril.Shared.Authentication;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Xunit;

namespace Andril.SecurityTests.MediaAccess;

public sealed class WorkstreamBPrivateStorageRuntimeTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task SupabasePrivateStorageClient_ValidatesOriginPinning_SignedUrls_AndBounds()
    {
        var handler = new FakeStorageHandler();
        var client = new SupabasePrivateStorageClient(new HttpClient(handler));
        var options = new SupabaseBucketStorageOptions
        {
            BucketName = "hobbies-gallery-private",
            ProjectUrl = "https://proj-test-123.supabase.co",
            SecretKey = "sb_secret_" + "test_only"
        };

        Assert.True(options.TryResolveTrustedOrigin("hobbies-gallery-private", out var origin));
        Assert.NotNull(origin);
        Assert.DoesNotContain("test_only", options.ToString());

        var payload = new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 };
        var upload = await client.UploadAsync(origin!, options.SecretKey!, options.BucketName, "gallery/a/b.jpg", payload, "image/jpeg", CancellationToken.None);
        Assert.Equal(StorageOperationStatus.Success, upload.Status);
        Assert.Equal("\"gen-1\"", upload.Version);

        var read = await client.ReadAsync(origin!, options.SecretKey!, options.BucketName, "gallery/a/b.jpg", 1024, "image/jpeg", CancellationToken.None);
        Assert.Equal(StorageOperationStatus.Success, read.Status);
        Assert.Equal(payload, read.Bytes);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(payload)), read.Sha256Hex);

        // External redirect host in signedURL must be rejected (anti-SSRF).
        handler.OverrideSignedUrl = "https://evil.example.net/storage/v1/object/sign/stolen?token=x";
        var rejectedSign = await client.CreateSignedDownloadUrlAsync(origin!, options.SecretKey!, options.BucketName, "gallery/a/b.jpg", 60, Now, CancellationToken.None);
        Assert.Equal(StorageOperationStatus.IntegrityFailure, rejectedSign.Status);

        handler.OverrideSignedUrl = "/storage/v1/object/sign/hobbies-gallery-private/gallery/a/b.jpg?token=sig123";
        var validSign = await client.CreateSignedDownloadUrlAsync(origin!, options.SecretKey!, options.BucketName, "gallery/a/b.jpg", 60, Now, CancellationToken.None);
        Assert.Equal(StorageOperationStatus.Success, validSign.Status);
        Assert.Equal("https://proj-test-123.supabase.co/storage/v1/object/sign/hobbies-gallery-private/gallery/a/b.jpg?token=sig123", validSign.SignedUrl!.ToString());
        Assert.Equal(Now.AddSeconds(60), validSign.ExpiresAtUtc);

        var deleteOk = await client.DeleteAsync(origin!, options.SecretKey!, options.BucketName, "gallery/a/b.jpg", CancellationToken.None);
        Assert.Equal(StorageOperationStatus.Success, deleteOk);
        var deleteMissing = await client.DeleteAsync(origin!, options.SecretKey!, options.BucketName, "gallery/a/b.jpg", CancellationToken.None);
        Assert.Equal(StorageOperationStatus.NotFound, deleteMissing);
    }

    [Fact]
    public void GalleryAndMapStorageRegistrations_FailClosedUnlessValidSupabaseConfigProvided()
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder().AddInMemoryCollection(
        [
            new("Hobbies:Gallery:Enabled", "true"),
            new("Hobbies:Gallery:RuntimeRole", "hobbies_gallery_runtime"),
            new("Hobbies:Gallery:Storage:BucketName", "hobbies-gallery-private"),
            new("Hobbies:Gallery:Storage:ProjectUrl", "https://proj-test-123.supabase.co"),
            new("Hobbies:Gallery:Storage:SecretKey", "sb_secret_" + "test_only"),
            new("Hobbies:Map:Enabled", "true"),
            new("Hobbies:Map:RuntimeRole", "hobbies_map_runtime"),
            new("Hobbies:Map:Storage:BucketName", "hobbies-map-private"),
            new("Hobbies:Map:Storage:ProjectUrl", "https://proj-test-123.supabase.co"),
            new("Hobbies:Map:Storage:SecretKey", "sb_secret_" + "test_only"),
            new("Database:ConnectionString", "Host=127.0.0.1;Database=andril;Username=runtime")
        ]).Build();

        services.AddSingleton<ICurrentUser, FakeActor>();
        services.AddSingleton<IOnboardingIdentity, FakeActor>();
        services.AddSingleton<IAccountRepository, FakeAccounts>();
        services.AddSingleton<ITrustedProfileTransactionExecutor, FakeExecutor>();
        services.AddSingleton<IHobbiesC04ProfileCompletionAuthority, HobbiesC04ProfileCompletionAuthority>();
        services.AddSingleton(TimeProvider.System);
        services.AddVerifiedHobbiesGallery(config);
        services.AddVerifiedHobbiesMap(config);

        using var provider = services.BuildServiceProvider(validateScopes: true);
        using var scope = provider.CreateScope();
        var sp = scope.ServiceProvider;

        Assert.IsType<SupabaseGalleryPrivateObjectStorage>(sp.GetRequiredService<IGalleryPrivateMediaAccessReader>());
        Assert.NotNull(sp.GetService<SupabaseGalleryPrivateObjectStorage>());
        // Camera photo evidence stays fail-closed DenyAll without an approved IMapCaptureStatementVerifier.
        Assert.IsType<DenyAllMapContributionPhotoEvidenceReader>(sp.GetRequiredService<IMapContributionPhotoEvidenceReader>());
    }

    [Fact]
    public async Task AdditionalProfilePhotos_FailsClosed503WhenInspectorUnavailable()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(
        [
            new("AdditionalProfilePhotos:Enabled", "true"),
            new("AdditionalProfilePhotos:Storage:BucketName", AdditionalProfilePhotosRuntimeExtensions.ApprovedBucket),
            new("AdditionalProfilePhotos:Storage:ProjectUrl", "https://proj-test-123.supabase.co"),
            new("AdditionalProfilePhotos:Storage:SecretKey", "sb_secret_" + "test_only")
        ]);
        builder.Services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, TestAuth>("Test", _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<ICurrentUser, FakeActor>();
        builder.Services.AddSingleton<IOnboardingIdentity, FakeActor>();
        builder.Services.AddSingleton<IAccountRepository, FakeAccounts>();
        builder.Services.AddSingleton<IPrivateProfileService, FakeProfiles>();
        builder.Services.AddSingleton<IAdditionalProfilePhotoRepository, FakeAdditionalRepo>();
        builder.Services.AddSingleton<IProfileImageInspector, UnavailableProfilePhotos>();
        builder.Services.AddVerifiedAdditionalProfilePhotos(builder.Configuration);

        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapVerifiedAdditionalProfilePhotos();
        await app.StartAsync();

        using var client = app.GetTestClient();
        using var body = new ByteArrayContent([0xFF, 0xD8, 0xFF, 0xD9]);
        using var response = await client.PostAsync("/api/v1/account/profiles/learning/photos/additional/1", body);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    private sealed class FakeStorageHandler : HttpMessageHandler
    {
        private readonly Dictionary<string, (byte[] Bytes, string Type)> _store = new(StringComparer.Ordinal);
        public string? OverrideSignedUrl { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post && path.Contains("/storage/v1/object/sign/", StringComparison.Ordinal))
            {
                var payload = JsonSerializer.Serialize(new { signedURL = OverrideSignedUrl ?? "/" });
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(payload, Encoding.UTF8, "application/json")
                };
            }

            if (request.Method == HttpMethod.Post)
            {
                var bytes = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
                _store[path] = (bytes, request.Content.Headers.ContentType?.MediaType ?? "application/octet-stream");
                var resp = new HttpResponseMessage(HttpStatusCode.Created);
                resp.Headers.ETag = new EntityTagHeaderValue("\"gen-1\"");
                return resp;
            }

            if (request.Method == HttpMethod.Get)
            {
                if (!_store.TryGetValue(path, out var entry))
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(entry.Bytes) };
                resp.Content.Headers.ContentType = new MediaTypeHeaderValue(entry.Type);
                resp.Headers.ETag = new EntityTagHeaderValue("\"gen-1\"");
                return resp;
            }

            if (request.Method == HttpMethod.Delete)
            {
                return _store.Remove(path)
                    ? new HttpResponseMessage(HttpStatusCode.NoContent)
                    : new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            return new HttpResponseMessage(HttpStatusCode.MethodNotAllowed);
        }
    }

    private sealed class FakeActor : ICurrentUser, IOnboardingIdentity
    {
        public Guid? UserId => Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        public bool IsAuthenticated => true;
        public bool IsConfirmedFor(Guid value) => value == UserId;
    }

    private sealed class FakeAccounts : IAccountRepository
    {
        public Task<Account?> FindBySubjectAsync(Guid subject, CancellationToken cancellationToken = default) => Task.FromResult<Account?>(null);
        public Task<Account> GetOrCreateAsync(Guid subject, DateTimeOffset now, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }

    private sealed class FakeExecutor : ITrustedProfileTransactionExecutor
    {
        public Task<T> ExecuteAsync<T>(
            string module,
            TrustedProfileOperation operation,
            ITrustedProfileOperationAuthority authority,
            Func<TrustedProfileContext, CancellationToken, Task<T>> action,
            Func<T, CancellationToken, Task>? postCommit = null,
            CancellationToken cancellationToken = default,
            bool writable = false,
            IsolationLevel isolationLevel = IsolationLevel.ReadCommitted) =>
            throw new NotImplementedException();
    }

    private sealed class FakeProfiles : IPrivateProfileService
    {
        public Task<PrivateProfileDto> GetAsync(string module, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<PrivateProfileDto> CreateAsync(string module, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }

    private sealed class FakeAdditionalRepo : IAdditionalProfilePhotoRepository
    {
        public Task<IReadOnlyList<AdditionalProfilePhotoRecord>> GetByProfileIdAsync(Guid profileId, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<AdditionalProfilePhotoRecord>>([]);
        public Task<AdditionalProfilePhotoRecord?> GetByProfileAndSlotAsync(Guid profileId, int slotIndex, CancellationToken cancellationToken = default) => Task.FromResult<AdditionalProfilePhotoRecord?>(null);
        public Task<AdditionalProfilePhotoRecord> UpsertSlotPhotoAsync(AdditionalProfilePhotoRecord record, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<bool> DeleteSlotPhotoAsync(Guid profileId, int slotIndex, CancellationToken cancellationToken = default) => Task.FromResult(false);
    }

    private sealed class TestAuth(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var identity = new ClaimsIdentity([new Claim("sub", "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa")], Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
        }
    }
}
