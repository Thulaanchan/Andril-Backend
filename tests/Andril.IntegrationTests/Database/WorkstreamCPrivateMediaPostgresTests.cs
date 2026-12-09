using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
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
using Andril.Common.Interfaces;
using Andril.Hobbies.Map.Contributions;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Common;
using Andril.Persistence.Repositories.Hobbies;
using Andril.Shared.Authentication;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;
using ModuleNames = Andril.Common.Accounts.StarterModules.StarterModules;

namespace Andril.IntegrationTests.Database;

public sealed class WorkstreamCPrivateMediaPostgresTests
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

    [Fact]
    public void WorkstreamCDbContexts_HaveNoPendingModelChanges()
    {
        var accountsOptions = new DbContextOptionsBuilder<AccountsDbContext>()
            .UseNpgsql("Host=127.0.0.1;Database=offline_check;Username=unused", npgsql =>
                npgsql.MigrationsHistoryTable("__EFMigrationsHistory", "andril_identity"))
            .Options;
        using var accountsDb = new AccountsDbContext(accountsOptions);
        Assert.False(accountsDb.Database.HasPendingModelChanges());

        var mapOptions = new DbContextOptionsBuilder<HobbiesMapDbContext>()
            .UseNpgsql("Host=127.0.0.1;Database=offline_check;Username=unused")
            .Options;
        using var mapDb = new HobbiesMapDbContext(mapOptions);
        Assert.False(mapDb.Database.HasPendingModelChanges());
    }

    [LocalPostgresFact]
    public async Task RestrictedRole_AdditionalPhotoDigestOrphanQueueAndMapCleanup_WorkEndToEndAndDenyDirectTableAccess()
    {
        await using var local = await LocalAccountDatabase.CreateAsync();
        string conn;
        await using (var connProbe = local.Open())
            conn = connProbe.Database.GetConnectionString()!;

        await using (var mapMigrate = new HobbiesMapDbContext(new DbContextOptionsBuilder<HobbiesMapDbContext>()
            .UseNpgsql(conn).Options))
        {
            await mapMigrate.Database.MigrateAsync();
        }

        var now = DateTimeOffset.UtcNow;
        var subject = Guid.NewGuid();
        var account = Account.Create(subject, now);
        var profile = PrivateModuleProfile.Create(account.Id, ModuleNames.Learning, now);
        profile.SetDraftFields(new("Media Guard", "Integrity", "private"));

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

        var roleName = "andril_b04_wsc_" + Guid.NewGuid().ToString("N")[..10];
        var rolePassword = "Wsc_" + Guid.NewGuid().ToString("N");
        await using (var owner = new NpgsqlConnection(conn))
        {
            await owner.OpenAsync();
            await using var cmd = new NpgsqlCommand($"""
                CREATE ROLE "{roleName}" LOGIN PASSWORD '{rolePassword}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS;
                GRANT USAGE ON SCHEMA andril_identity TO "{roleName}";
                GRANT EXECUTE ON FUNCTION andril_identity.upsert_additional_photo_digest(uuid,uuid,varchar,timestamptz) TO "{roleName}";
                GRANT EXECUTE ON FUNCTION andril_identity.read_additional_photo_digest(uuid,uuid) TO "{roleName}";
                GRANT EXECUTE ON FUNCTION andril_identity.enqueue_additional_photo_orphan(uuid,varchar,timestamptz) TO "{roleName}";
                GRANT EXECUTE ON FUNCTION andril_identity.claim_due_additional_photo_orphans(integer,timestamptz,timestamptz) TO "{roleName}";
                GRANT EXECUTE ON FUNCTION andril_identity.complete_additional_photo_orphan(uuid,boolean,timestamptz,timestamptz) TO "{roleName}";
                """, owner);
            await cmd.ExecuteNonQueryAsync();
        }

        var restrictedConn = new NpgsqlConnectionStringBuilder(conn)
        {
            Username = roleName,
            Password = rolePassword,
            Pooling = false
        }.ConnectionString;

        // Verify direct DML against additional_photo_digests and additional_photo_orphan_queue is strictly denied under restricted role.
        await using (var restricted = new NpgsqlConnection(restrictedConn))
        {
            await restricted.OpenAsync();
            await using var dmlDenied = new NpgsqlCommand("SELECT COUNT(*) FROM andril_identity.additional_photo_digests", restricted);
            await Assert.ThrowsAnyAsync<PostgresException>(() => dmlDenied.ExecuteScalarAsync());

            await using var queueDenied = new NpgsqlCommand("SELECT COUNT(*) FROM andril_identity.additional_photo_orphan_queue", restricted);
            await Assert.ThrowsAnyAsync<PostgresException>(() => queueDenied.ExecuteScalarAsync());
        }

        // Verify upload persists SHA-256 digest, content tamper detection fails closed (503), and failed delete enqueues durable orphan cleanup.
        var fakeStorage = new FlakyDeleteSupabaseStorage();
        var actor = new TestActor(subject);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(
        [
            new("AdditionalProfilePhotos:Enabled", "true"),
            new("AdditionalProfilePhotos:Storage:BucketName", AdditionalProfilePhotosRuntimeExtensions.ApprovedBucket),
            new("AdditionalProfilePhotos:Storage:ProjectUrl", "https://proj-test-123.supabase.co"),
            new("AdditionalProfilePhotos:Storage:SecretKey", "sb_secret_test_only")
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
        using var upload = await client.PostAsync("/api/v1/account/profiles/learning/photos/additional/1", new ByteArrayContent(ValidBaselineJpeg));
        Assert.Equal(HttpStatusCode.OK, upload.StatusCode);
        var uploadedSlot = await upload.Content.ReadFromJsonAsync<AdditionalPhotoSlotDto>();
        Assert.NotNull(uploadedSlot?.ObjectKey);

        // Tamper storage bytes with equal length & valid JPEG header -> digest verification MUST fail closed 503.
        fakeStorage.CorruptNextReadDigest = true;
        using var tamperedRead = await client.GetAsync("/api/v1/account/profiles/learning/photos/additional/1/content");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, tamperedRead.StatusCode);
        fakeStorage.CorruptNextReadDigest = false;

        // Transient delete failure on slot deletion enqueues durable orphan cleanup, then restricted-role worker clears it.
        fakeStorage.FailNextDelete = true;
        using var del = await client.DeleteAsync("/api/v1/account/profiles/learning/photos/additional/1");
        Assert.Equal(HttpStatusCode.NoContent, del.StatusCode);
        Assert.True(fakeStorage.Objects.ContainsKey($"{AdditionalProfilePhotosRuntimeExtensions.ApprovedBucket}/{uploadedSlot!.ObjectKey}"));
        fakeStorage.FailNextDelete = false;

        await using (var restricted = new NpgsqlConnection(restrictedConn))
        {
            await restricted.OpenAsync();
            await using var claimCmd = new NpgsqlCommand(
                "SELECT id, object_key FROM andril_identity.claim_due_additional_photo_orphans(10, @now, @until)", restricted);
            claimCmd.Parameters.AddWithValue("now", DateTimeOffset.UtcNow);
            claimCmd.Parameters.AddWithValue("until", DateTimeOffset.UtcNow.AddMinutes(5));
            Guid queueId;
            string objectKey;
            await using (var reader = await claimCmd.ExecuteReaderAsync())
            {
                Assert.True(await reader.ReadAsync());
                queueId = reader.GetGuid(0);
                objectKey = reader.GetString(1);
            }
            Assert.Equal(uploadedSlot.ObjectKey, objectKey);

            var status = await fakeStorage.DeleteAsync(
                new Uri("https://proj-test-123.supabase.co"),
                "sb_secret_test_only",
                AdditionalProfilePhotosRuntimeExtensions.ApprovedBucket,
                objectKey,
                CancellationToken.None);
            Assert.Equal(StorageOperationStatus.Success, status);

            await using var completeCmd = new NpgsqlCommand(
                "SELECT andril_identity.complete_additional_photo_orphan(@id, true, @now, @now)", restricted);
            completeCmd.Parameters.AddWithValue("id", queueId);
            completeCmd.Parameters.AddWithValue("now", DateTimeOffset.UtcNow);
            Assert.True(await completeCmd.ExecuteScalarAsync() is true);
        }

        // Also verify Hobbies Map PostgresMapOrphanCleanupBatchReconciler only deletes expired unfinalized rows (>24h).
        var attractionId = Guid.NewGuid();
        var oldSessionId = Guid.NewGuid();
        var newSessionId = Guid.NewGuid();
        var orphanMediaId = Guid.NewGuid();
        var recentMediaId = Guid.NewGuid();
        var oldAt = DateTimeOffset.UtcNow.AddHours(-30);
        var newAt = DateTimeOffset.UtcNow.AddMinutes(-10);
        var mapWriter = new RecordingMapObjectWriter();
        await using (var mapOwner = new NpgsqlConnection(conn))
        {
            await mapOwner.OpenAsync();
            await using var insertMap = new NpgsqlCommand($"""
                GRANT USAGE ON SCHEMA andril_hobbies TO "{roleName}";
                GRANT SELECT, UPDATE ON andril_hobbies.map_private_media TO "{roleName}";
                GRANT SELECT ON andril_hobbies.map_contributions TO "{roleName}";

                INSERT INTO andril_hobbies.map_attractions (attraction_id, name, latitude, longitude)
                VALUES (@attrId, 'Orphan Cleanup Attraction', 6.9271, 79.8612);

                INSERT INTO andril_hobbies.map_contribution_capture_sessions (
                    session_id, owner_hobbies_module_profile_id, attraction_id, started_at_utc, completed_at_utc)
                VALUES
                    (@sess1, @prof, @attrId, @oldAt, NULL),
                    (@sess2, @prof, @attrId, @newAt, NULL);

                INSERT INTO andril_hobbies.map_private_media(
                    media_id, subject_id, profile_id, attraction_id, session_id, capture_challenge, reserved_at, upload_expires_at)
                VALUES
                    (@oldId, @sub, @prof, @attrId, @sess1, @chal1, @oldAt, @oldExp),
                    (@newId, @sub, @prof, @attrId, @sess2, @chal2, @newAt, @newExp);
                """, mapOwner);
            insertMap.Parameters.AddWithValue("attrId", attractionId);
            insertMap.Parameters.AddWithValue("oldId", orphanMediaId);
            insertMap.Parameters.AddWithValue("newId", recentMediaId);
            insertMap.Parameters.AddWithValue("sub", subject);
            insertMap.Parameters.AddWithValue("prof", profile.Id);
            insertMap.Parameters.AddWithValue("sess1", oldSessionId);
            insertMap.Parameters.AddWithValue("sess2", newSessionId);
            insertMap.Parameters.AddWithValue("chal1", Guid.NewGuid());
            insertMap.Parameters.AddWithValue("chal2", Guid.NewGuid());
            insertMap.Parameters.AddWithValue("oldAt", oldAt);
            insertMap.Parameters.AddWithValue("oldExp", oldAt.AddSeconds(60));
            insertMap.Parameters.AddWithValue("newAt", newAt);
            insertMap.Parameters.AddWithValue("newExp", newAt.AddSeconds(60));
            await insertMap.ExecuteNonQueryAsync();
        }

        var mapFactory = new SimpleMapDbContextFactory(restrictedConn);
        var mapReconciler = new PostgresMapOrphanCleanupBatchReconciler(mapFactory, mapWriter, TimeProvider.System);
        // Foreign actor under FORCE RLS sees and cleans 0 orphans belonging to target owner:
        Assert.Equal(0, await mapReconciler.CleanDueOrphansForActorAsync(Guid.NewGuid(), Guid.NewGuid(), 10));
        // Authorized actor scope under FORCE RLS cleans ONLY the expired (>24h) unfinalized orphan:
        var mapCleaned = await mapReconciler.CleanDueOrphansForActorAsync(subject, profile.Id, 10);
        Assert.Equal(1, mapCleaned);
        Assert.Single(mapWriter.DeletedMediaIds, orphanMediaId);
    }

    private sealed class SimpleMapDbContextFactory(string conn) : IDbContextFactory<HobbiesMapDbContext>
    {
        public HobbiesMapDbContext CreateDbContext() =>
            new(new DbContextOptionsBuilder<HobbiesMapDbContext>().UseNpgsql(conn).Options);
    }

    private sealed class RecordingMapObjectWriter : IMapPrivateMediaObjectWriter
    {
        public ConcurrentBag<Guid> DeletedMediaIds { get; } = [];
        public Task<bool> CreateAsync(MapMediaReservation reservation, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken) =>
            Task.FromResult(true);
        public Task<bool> DeleteOrphanAsync(MapMediaReservation reservation, CancellationToken cancellationToken)
        {
            DeletedMediaIds.Add(reservation.MediaId);
            return Task.FromResult(true);
        }
    }

    private sealed class FlakyDeleteSupabaseStorage : ISupabasePrivateStorageClient
    {
        public ConcurrentDictionary<string, byte[]> Objects { get; } = new(StringComparer.Ordinal);
        public bool FailNextDelete { get; set; }
        public bool CorruptNextReadDigest { get; set; }

        public Task<StorageUploadResult> UploadAsync(Uri origin, string secretKey, string bucket, string objectKey, ReadOnlyMemory<byte> bytes, string contentType, CancellationToken cancellationToken)
        {
            Objects[$"{bucket}/{objectKey}"] = bytes.ToArray();
            return Task.FromResult(new StorageUploadResult(StorageOperationStatus.Success, "\"v1\""));
        }

        public Task<StorageReadResult> ReadAsync(Uri origin, string secretKey, string bucket, string objectKey, int maximumBytes, string expectedContentType, CancellationToken cancellationToken)
        {
            if (!Objects.TryGetValue($"{bucket}/{objectKey}", out var bytes))
                return Task.FromResult(new StorageReadResult(StorageOperationStatus.NotFound));

            var copy = bytes.ToArray();
            if (CorruptNextReadDigest && copy.Length > 10)
                copy[^5] ^= 0x55;
            return Task.FromResult(new StorageReadResult(StorageOperationStatus.Success, copy, Convert.ToHexString(SHA256.HashData(copy)), "\"v1\""));
        }

        public Task<StorageOperationStatus> DeleteAsync(Uri origin, string secretKey, string bucket, string objectKey, CancellationToken cancellationToken)
        {
            if (FailNextDelete)
                return Task.FromResult(StorageOperationStatus.TransientFailure);
            return Task.FromResult(Objects.TryRemove($"{bucket}/{objectKey}", out _) ? StorageOperationStatus.Success : StorageOperationStatus.NotFound);
        }

        public Task<StorageSignedUrlResult> CreateSignedDownloadUrlAsync(Uri origin, string secretKey, string bucket, string objectKey, int expiresInSeconds, DateTimeOffset nowUtc, CancellationToken cancellationToken) =>
            Task.FromResult(new StorageSignedUrlResult(StorageOperationStatus.NotFound));
    }

    private sealed class ApprovedTestInspector(byte[] normalizedBytes) : IProfileImageInspector
    {
        public bool IsApprovedAndConfigured => true;
        public Task<SafeProfileImage> InspectAsync(byte[] bytes, CancellationToken cancellationToken) =>
            Task.FromResult(new SafeProfileImage(normalizedBytes, "image/jpeg", 3, 3));
    }

    private sealed class TestActor(Guid subject) : ICurrentUser, IOnboardingIdentity
    {
        public Guid? UserId => subject;
        public bool IsAuthenticated => true;
        public bool IsConfirmedFor(Guid value) => value == subject;
    }

    private sealed class StaticCatalog : IPolicyCatalogProvider
    {
        public PolicyCatalog GetCurrent() => new(new("v1", "https://example.invalid/terms", "en"), new("v1", "https://example.invalid/privacy", "en"), new("v1", "https://example.invalid/community", "en"));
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
