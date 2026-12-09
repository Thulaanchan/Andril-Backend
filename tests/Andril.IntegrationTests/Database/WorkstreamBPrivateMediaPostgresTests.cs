using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using Andril.API.Extensions;
using Andril.API.Integrations.Storage;
using Andril.Common.Accounts;
using Andril.Common.Accounts.Eligibility;
using Andril.Common.Accounts.Onboarding;
using Andril.Common.Accounts.Policies;
using Andril.Common.Accounts.Profiles;
using Andril.Common.Accounts.StarterModules;
using Andril.Common.DTOs;
using Andril.Common.Interfaces;
using Andril.Hobbies.DTOs;
using Andril.Hobbies.Interfaces;
using Andril.Hobbies.Map.Contributions;
using Andril.Persistence.Repositories.Common;
using Andril.Shared.Authentication;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;
using ModuleNames = Andril.Common.Accounts.StarterModules.StarterModules;

namespace Andril.IntegrationTests.Database;

public sealed class WorkstreamBPrivateMediaPostgresTests
{
    private static readonly byte[] ValidBaselineJpeg = Convert.FromBase64String(
        "/9j/4AAQSkZJRgABAQEAYABgAAD/2wBDAAgGBgcGBQgHBwcJCQgKDBQNDAsLDBkSEw8UHRofHh0aHBwgJC4nICIsIxwcKDcpLDAx" +
        "NDQ0Hyc5PTgyPC4zNDL/2wBDAQkJCQwLDBgNDRgyIRwhMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIy" +
        "MjIyMjIyMjL/wAARCAADAAMDASIAAhEBAxEB/8QAHwAAAQUBAQEBAQEAAAAAAAAAAAECAwQFBgcICQoL/8QAtRAAAgEDAwIEAwUF" +
        "BAQAAAF9AQIDAAQRBRIhMUEGE1FhByJxFDKBkaEII0KxwRVS0fAkM2JyggkKFhcYGRolJicoKSo0NTY3ODk6Q0RFRkdISUpTVFVW" +
        "V1hZWmNkZWZnaGlqc3R1dnd4eXqDhIWGh4iJipKTlJWWl5iZmqKjpKWmp6ipqrKztLW2t7i5usLDxMXGx8jJytLT1NXW19jZ2uHi" +
        "4+Tl5ufo6erx8vP09fb3+Pn6/8QAHwEAAwEBAQEBAQEBAQAAAAAAAAECAwQFBgcICQoL/8QAtREAAgECBAQDBAcFBAQAAQJ3AAEC" +
        "AxEEBSExBhJBUQdhcRMiMoEIFEKRobHBCSMzUvAVYnLRChYkNOEl8RcYGRomJygpKjU2Nzg5OkNERUZHSElKU1RVVldYWVpjZGVm" +
        "Z2hpanN0dXZ3eHl6goOEhYaHiImKkpOUlZaXmJmaoqOkpaanqKmqsrO0tba3uLm6wsPExcbHyMnK0tPU1dbX2Nna4uPk5ebn6Onq" +
        "8vP09fb3+Pn6/9oADAMBAAIRAxEAPwD5/ooooA//2Q==");

    [LocalPostgresFact]
    public async Task AdditionalProfilePhotos_UploadsReadsDeletesSlots_AndCleansUpSupersededObjectsOnPostgres()
    {
        await using var local = await LocalAccountDatabase.CreateAsync();
        var now = DateTimeOffset.UtcNow;
        var subject = Guid.NewGuid();
        var account = Account.Create(subject, now);
        var profile = PrivateModuleProfile.Create(account.Id, ModuleNames.Learning, now);
        profile.SetDraftFields(new("Slot Owner", "Testing", "private"));

        await using (var seed = local.Open())
        {
            seed.Accounts.Add(account);
            seed.Demographics.Add(AccountDemographics.Create(account.Id, new(2000, 1, 1), "other", now));
            seed.PolicyRecords.AddRange(
                AccountPolicyRecord.Create(account.Id, PolicyActions.TermsAgreed, "v1", now),
                AccountPolicyRecord.Create(account.Id, PolicyActions.PrivacyAcknowledged, "v1", now));
            seed.StarterMemberships.Add(StarterMembership.Create(account.Id, ModuleNames.Learning, false, now));
            seed.PrivateProfiles.Add(profile);
            await seed.SaveChangesAsync();
        }

        var fakeStorage = new InMemorySupabaseStorage();
        var actor = new TestActor(subject);

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(
        [
            new("AdditionalProfilePhotos:Enabled", "true"),
            new("AdditionalProfilePhotos:Storage:BucketName", AdditionalProfilePhotosRuntimeExtensions.ApprovedBucket),
            new("AdditionalProfilePhotos:Storage:ProjectUrl", "https://proj-test-123.supabase.co"),
            new("AdditionalProfilePhotos:Storage:SecretKey", "sb_secret_" + "test_only")
        ]);
        builder.Services.AddAuthentication("Test").AddScheme<TestAuthOptions, TestAuthHandler>("Test", o => o.Subject = subject);
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton(local.Open());
        builder.Services.AddSingleton<ICurrentUser>(actor);
        builder.Services.AddSingleton<IOnboardingIdentity>(actor);
        builder.Services.AddSingleton<IPolicyCatalogProvider>(new StaticCatalog());
        builder.Services.AddScoped<IAccountRepository, AccountRepository>();
        builder.Services.AddScoped<IPrivateProfileRepository, PrivateProfileRepository>();
        builder.Services.AddScoped<IPrivateProfileService, PrivateProfileService>();
        builder.Services.AddScoped<IAdditionalProfilePhotoRepository, AdditionalProfilePhotoRepository>();
        builder.Services.AddSingleton<IProfileImageInspector>(new ApprovedTestInspector(ValidBaselineJpeg));
        builder.Services.AddSingleton<ISupabasePrivateStorageClient>(fakeStorage);
        builder.Services.AddVerifiedAdditionalProfilePhotos(builder.Configuration);

        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapVerifiedAdditionalProfilePhotos();
        await app.StartAsync();

        using var client = app.GetTestClient();

        // Upload slot 1 -> persists DB row & storage object
        using var firstRes = await client.PostAsync("/api/v1/account/profiles/learning/photos/additional/1", new ByteArrayContent(ValidBaselineJpeg));
        Assert.Equal(HttpStatusCode.OK, firstRes.StatusCode);
        Assert.Contains("no-store", firstRes.Headers.CacheControl?.ToString() ?? string.Empty);
        var slot1 = await firstRes.Content.ReadFromJsonAsync<AdditionalPhotoSlotDto>();
        Assert.Equal(1, slot1!.SlotIndex);
        Assert.Single(fakeStorage.Objects);

        // Read metadata list and content bytes
        var list = await client.GetFromJsonAsync<AdditionalPhotosListDto>("/api/v1/account/profiles/learning/photos/additional");
        Assert.Equal(AdditionalProfilePhotoRecord.MaxSlotIndex, list!.Capacity);
        Assert.Equal(AdditionalProfilePhotoRecord.MaxSlotIndex, list.Slots.Count);
        Assert.Single(list.Slots, s => s.HasPhoto);
        var contentBytes = await client.GetByteArrayAsync("/api/v1/account/profiles/learning/photos/additional/1/content");
        Assert.Equal(ValidBaselineJpeg, contentBytes);

        // Overwrite slot 1 -> deletes prior superseded object
        var priorKey = fakeStorage.Objects.Keys.Single();
        using var replaceRes = await client.PostAsync("/api/v1/account/profiles/learning/photos/additional/1", new ByteArrayContent(ValidBaselineJpeg));
        Assert.Equal(HttpStatusCode.OK, replaceRes.StatusCode);
        Assert.Single(fakeStorage.Objects);
        Assert.DoesNotContain(priorKey, fakeStorage.Objects.Keys);

        // Delete slot 1 -> deletes DB row & storage object
        using var deleteRes = await client.DeleteAsync("/api/v1/account/profiles/learning/photos/additional/1");
        Assert.Equal(HttpStatusCode.NoContent, deleteRes.StatusCode);
        Assert.Empty(fakeStorage.Objects);

        // Foreign / unconfirmed identity denied cleanly
        actor.Confirmed = false;
        using var denied = await client.GetAsync("/api/v1/account/profiles/learning/photos/additional");
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
    }

    [LocalPostgresFact]
    public async Task HobbiesGalleryAndMapStorage_EnforceSignedUrlUploadCleanupAndFailClosedCameraCaptureOnPostgres()
    {
        await using var fixture = await WorkstreamBRestrictedRolePostgresTests.RestrictedFixture.CreateAsync();
        await using (var galleryDb = fixture.OpenGallery(fixture.OwnerConnection))
            await galleryDb.Database.MigrateAsync();
        await using (var mapDb = fixture.OpenMap(fixture.OwnerConnection))
            await mapDb.Database.MigrateAsync();

        var ownerA = Guid.NewGuid();
        var activeAttraction = Guid.NewGuid();
        await fixture.ExecOwnerAsync($"""
            INSERT INTO andril_hobbies.map_attractions (attraction_id, name, latitude, longitude)
            VALUES ('{activeAttraction}', 'Botanical Garden', 6.9271, 79.8612);
            INSERT INTO andril_hobbies.map_attraction_lifecycle (attraction_id, is_active, version, operation_sequence, last_receipt_id)
            VALUES ('{activeAttraction}', true, 0, 0, NULL);
            GRANT USAGE ON SCHEMA andril_hobbies TO "{fixture.RuntimeRole}";
            GRANT SELECT, INSERT, UPDATE, DELETE ON andril_hobbies."GalleryMedia",
                andril_hobbies."GalleryPreferences",
                andril_hobbies."GalleryUploadOperations" TO "{fixture.RuntimeRole}";
            GRANT SELECT ON andril_hobbies.map_attractions, andril_hobbies.map_attraction_lifecycle TO "{fixture.RuntimeRole}";
            GRANT SELECT, INSERT, UPDATE ON andril_hobbies.map_contribution_capture_sessions TO "{fixture.RuntimeRole}";
            """);

        var fakeStorage = new InMemorySupabaseStorage();
        var actor = new FixedHobbiesActor(ownerA);

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(
        [
            new("Hobbies:Gallery:Enabled", "true"),
            new("Hobbies:Gallery:RuntimeRole", fixture.RuntimeRole),
            new("Hobbies:Gallery:ConnectionString", fixture.RuntimeConnection),
            new("Hobbies:Gallery:Storage:BucketName", "hobbies-gallery-private"),
            new("Hobbies:Gallery:Storage:ProjectUrl", "https://proj-test-123.supabase.co"),
            new("Hobbies:Gallery:Storage:SecretKey", "sb_secret_" + "test_only"),
            new("Hobbies:Map:Enabled", "true"),
            new("Hobbies:Map:RuntimeRole", fixture.RuntimeRole),
            new("Hobbies:Map:ConnectionString", fixture.RuntimeConnection),
            new("Hobbies:Map:Storage:BucketName", "hobbies-map-private"),
            new("Hobbies:Map:Storage:ProjectUrl", "https://proj-test-123.supabase.co"),
            new("Hobbies:Map:Storage:SecretKey", "sb_secret_" + "test_only")
        ]);
        builder.Services.AddAuthentication("Test").AddScheme<TestAuthOptions, TestAuthHandler>("Test", o => o.Subject = ownerA);
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<ISupabasePrivateStorageClient>(fakeStorage);
        builder.Services.AddVerifiedHobbiesGallery(builder.Configuration);
        builder.Services.AddVerifiedHobbiesMap(builder.Configuration);
        builder.Services.AddSingleton<IGalleryActorContext>(actor);
        builder.Services.AddSingleton<IMapCaptureSessionAccessReader>(new FixedMapAccess(ownerA));

        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapVerifiedHobbiesGallery();
        app.MapVerifiedHobbiesMap();
        await app.StartAsync();

        using var client = app.GetTestClient();

        // 1. Gallery upload -> signed download URL -> logical delete triggers private object deletion.
        var opId = Guid.NewGuid();
        using var uploadReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/hobbies/gallery/photos")
        {
            Content = new ByteArrayContent(ValidBaselineJpeg)
        };
        uploadReq.Content.Headers.ContentType = new("image/jpeg");
        uploadReq.Headers.Add("Idempotency-Key", opId.ToString("D"));
        using var uploadRes = await client.SendAsync(uploadReq);
        Assert.Equal(HttpStatusCode.OK, uploadRes.StatusCode);
        var uploaded = await uploadRes.Content.ReadFromJsonAsync<UploadGalleryResult>();
        Assert.NotEqual(Guid.Empty, uploaded!.MediaId);
        Assert.Single(fakeStorage.Objects);

        using var signedRes = await client.GetAsync($"/api/v1/hobbies/gallery/{uploaded.MediaId}/access");
        Assert.Equal(HttpStatusCode.OK, signedRes.StatusCode);
        var signed = await signedRes.Content.ReadFromJsonAsync<SignedAccessResult>();
        Assert.StartsWith("https://proj-test-123.supabase.co/storage/v1/object/sign/hobbies-gallery-private/", signed!.SignedUrl);

        using var deleteRes = await client.DeleteAsync($"/api/v1/hobbies/gallery/{uploaded.MediaId}");
        Assert.Equal(HttpStatusCode.NoContent, deleteRes.StatusCode);
        Assert.Empty(fakeStorage.Objects);

        // 2. Map camera upload stays fail-closed 503 when IMapCaptureStatementVerifier is not configured.
        using var sessionRes = await client.PostAsJsonAsync("/api/v1/hobbies/map/capture-sessions", new { attractionId = activeAttraction });
        Assert.Equal(HttpStatusCode.OK, sessionRes.StatusCode);
        var session = await sessionRes.Content.ReadFromJsonAsync<CaptureSessionResult>();

        using var mapPhotoRes = await client.PostAsync(
            $"/api/v1/hobbies/map/capture-sessions/{session!.SessionId}/photos?attractionId={activeAttraction}",
            new ByteArrayContent(ValidBaselineJpeg));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, mapPhotoRes.StatusCode);
    }

    private sealed record UploadGalleryResult(Guid MediaId);
    private sealed record SignedAccessResult(Guid MediaId, string SignedUrl, DateTimeOffset ExpiresAtUtc);
    private sealed record CaptureSessionResult(Guid SessionId);

    private sealed class InMemorySupabaseStorage : ISupabasePrivateStorageClient
    {
        public ConcurrentDictionary<string, byte[]> Objects { get; } = new(StringComparer.Ordinal);

        public Task<StorageUploadResult> UploadAsync(Uri origin, string secretKey, string bucket, string objectKey, ReadOnlyMemory<byte> bytes, string contentType, CancellationToken cancellationToken)
        {
            var key = $"{bucket}/{objectKey}";
            if (!Objects.TryAdd(key, bytes.ToArray()))
                return Task.FromResult(new StorageUploadResult(StorageOperationStatus.Conflict));
            return Task.FromResult(new StorageUploadResult(StorageOperationStatus.Success, "\"v1\""));
        }

        public Task<StorageReadResult> ReadAsync(Uri origin, string secretKey, string bucket, string objectKey, int maximumBytes, string expectedContentType, CancellationToken cancellationToken)
        {
            var key = $"{bucket}/{objectKey}";
            if (!Objects.TryGetValue(key, out var bytes))
                return Task.FromResult(new StorageReadResult(StorageOperationStatus.NotFound));
            return Task.FromResult(new StorageReadResult(StorageOperationStatus.Success, bytes, Convert.ToHexString(SHA256.HashData(bytes)), "\"v1\""));
        }

        public Task<StorageOperationStatus> DeleteAsync(Uri origin, string secretKey, string bucket, string objectKey, CancellationToken cancellationToken) =>
            Task.FromResult(Objects.TryRemove($"{bucket}/{objectKey}", out _) ? StorageOperationStatus.Success : StorageOperationStatus.NotFound);

        public Task<StorageSignedUrlResult> CreateSignedDownloadUrlAsync(Uri origin, string secretKey, string bucket, string objectKey, int expiresInSeconds, DateTimeOffset nowUtc, CancellationToken cancellationToken) =>
            Task.FromResult(Objects.ContainsKey($"{bucket}/{objectKey}")
                ? new StorageSignedUrlResult(StorageOperationStatus.Success, new Uri(origin, $"/storage/v1/object/sign/{bucket}/{objectKey}?token=test"), nowUtc.AddSeconds(expiresInSeconds))
                : new StorageSignedUrlResult(StorageOperationStatus.NotFound));
    }

    private sealed class ApprovedTestInspector(byte[] normalizedBytes) : IProfileImageInspector
    {
        public bool IsApprovedAndConfigured => true;
        public Task<SafeProfileImage> InspectAsync(byte[] bytes, CancellationToken cancellationToken) =>
            Task.FromResult(new SafeProfileImage(normalizedBytes, "image/jpeg", 3, 3));
    }

    private sealed class TestActor(Guid subject) : ICurrentUser, IOnboardingIdentity
    {
        public bool Confirmed { get; set; } = true;
        public Guid? UserId => subject;
        public bool IsAuthenticated => true;
        public bool IsConfirmedFor(Guid value) => Confirmed && value == subject;
    }

    private sealed class StaticCatalog : IPolicyCatalogProvider
    {
        public PolicyCatalog GetCurrent() => new(new("v1", "https://example.invalid/terms", "en"), new("v1", "https://example.invalid/privacy", "en"), new("v1", "https://example.invalid/community", "en"));
    }

    private sealed class FixedHobbiesActor(Guid profileId) : IGalleryActorContext
    {
        public GalleryActor? Current => new(profileId, "Hobbies", true);
    }

    private sealed class FixedMapAccess(Guid profileId) : IMapCaptureSessionAccessReader
    {
        public Task<Guid?> ResolveAuthorizedProfileIdAsync(Guid attractionId, CancellationToken cancellationToken = default) => Task.FromResult<Guid?>(profileId);
    }

    private sealed class TestAuthOptions : AuthenticationSchemeOptions
    {
        public Guid Subject { get; set; }
    }

    private sealed class TestAuthHandler(IOptionsMonitor<TestAuthOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<TestAuthOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var identity = new ClaimsIdentity([new Claim("sub", Options.Subject.ToString())], Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
        }
    }
}
