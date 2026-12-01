using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using Andril.API.Extensions;
using Andril.Hobbies.DTOs;
using Andril.Hobbies.Interfaces;
using Andril.Hobbies.Map.Contributions;
using Andril.Hobbies.Map.LocationValidation;
using Andril.Hobbies.Map.Places;
using Andril.Persistence.DbContexts;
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
using Xunit;

namespace Andril.IntegrationTests.Database;

public sealed class HobbiesRuntimePostgresTests
{
    [LocalPostgresFact]
    public async Task HobbiesGalleryRuntime_HttpEndpoints_EnforceRestrictedRoleSessionAndOwnerIsolation()
    {
        await using var fixture = await WorkstreamBRestrictedRolePostgresTests.RestrictedFixture.CreateAsync();
        await using (var galleryDb = fixture.OpenGallery(fixture.OwnerConnection))
            await galleryDb.Database.MigrateAsync();

        var ownerA = Guid.NewGuid();
        var ownerB = Guid.NewGuid();
        var coverA = Guid.NewGuid();
        var secondA = Guid.NewGuid();
        var mediaB = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        await fixture.ExecOwnerAsync($"""
            INSERT INTO andril_hobbies."GalleryMedia"
            ("Id","OwnerModuleProfileId","Module","Title","Category","MediaType","StorageObjectKey","IsPrivate","IsDeleted","CreatedAtUtc")
            VALUES
            ('{coverA}', '{ownerA}', 'Hobbies', 'Cover A', 'Nature', 'image/jpeg', 'obj-a1', true, false, '{now:O}'),
            ('{secondA}', '{ownerA}', 'Hobbies', 'Second A', 'Nature', 'image/jpeg', 'obj-a2', true, false, '{now.AddSeconds(1):O}'),
            ('{mediaB}', '{ownerB}', 'Hobbies', 'Owner B', 'Nature', 'image/jpeg', 'obj-b1', true, false, '{now.AddSeconds(2):O}');
            INSERT INTO andril_hobbies."GalleryPreferences" ("OwnerModuleProfileId", "CoverMediaId")
            VALUES ('{ownerA}', '{coverA}'), ('{ownerB}', '{mediaB}');
            GRANT USAGE ON SCHEMA andril_hobbies TO "{fixture.RuntimeRole}";
            GRANT SELECT, INSERT, UPDATE, DELETE ON andril_hobbies."GalleryMedia",
                andril_hobbies."GalleryPreferences",
                andril_hobbies."GalleryUploadOperations" TO "{fixture.RuntimeRole}";
            """);

        var actor = new MutableHobbiesActor(ownerA);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(
        [
            new("Hobbies:Gallery:Enabled", "true"),
            new("Hobbies:Gallery:RuntimeRole", fixture.RuntimeRole),
            new("Hobbies:Gallery:ConnectionString", fixture.RuntimeConnection)
        ]);
        builder.Services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, TestAuthHandler>("Test", _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddVerifiedHobbiesGallery(builder.Configuration);
        builder.Services.AddSingleton<IGalleryActorContext>(actor);

        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapVerifiedHobbiesGallery();
        await app.StartAsync();

        using var client = app.GetTestClient();
        // Send spoofed header to prove runtime binds strictly from server actor context.
        client.DefaultRequestHeaders.Add("X-Profile-Id", ownerB.ToString());

        using var listRes = await client.GetAsync("/api/v1/hobbies/gallery");
        Assert.Equal(HttpStatusCode.OK, listRes.StatusCode);
        Assert.Contains("no-store", listRes.Headers.CacheControl?.ToString() ?? string.Empty);
        var items = await listRes.Content.ReadFromJsonAsync<GalleryPhotoDto[]>();
        Assert.NotNull(items);
        Assert.Equal(2, items.Length);
        Assert.DoesNotContain(items, i => i.Id == mediaB);

        // Foreign media ID -> 404 under RLS + owner check.
        using var foreignRes = await client.GetAsync($"/api/v1/hobbies/gallery/{mediaB}");
        Assert.Equal(HttpStatusCode.NotFound, foreignRes.StatusCode);

        // Update owned title + verify cover conflict on delete.
        using var patchRes = await client.PatchAsJsonAsync($"/api/v1/hobbies/gallery/{secondA}/title", new { title = "Renamed Second A" });
        Assert.Equal(HttpStatusCode.NoContent, patchRes.StatusCode);
        var updatedItemRes = await client.GetFromJsonAsync<GalleryPhotoDto>($"/api/v1/hobbies/gallery/{secondA}");
        Assert.Equal("Renamed Second A", updatedItemRes?.Title);

        using var deleteCoverRes = await client.DeleteAsync($"/api/v1/hobbies/gallery/{coverA}");
        Assert.Equal(HttpStatusCode.Conflict, deleteCoverRes.StatusCode);

        using var deleteSecondRes = await client.DeleteAsync($"/api/v1/hobbies/gallery/{secondA}");
        Assert.Equal(HttpStatusCode.NoContent, deleteSecondRes.StatusCode);
    }

    [LocalPostgresFact]
    public async Task HobbiesMapRuntime_AttractionAccessCaptureSessionAndFailClosedSubmission_EnforceRestrictedRoleAndNoFabricatedPrecision()
    {
        await using var fixture = await WorkstreamBRestrictedRolePostgresTests.RestrictedFixture.CreateAsync();
        await using (var mapDb = fixture.OpenMap(fixture.OwnerConnection))
            await mapDb.Database.MigrateAsync();

        var ownerA = Guid.NewGuid();
        var ownerB = Guid.NewGuid();
        var activeAttraction = Guid.NewGuid();
        var inactiveAttraction = Guid.NewGuid();
        var contribA = Guid.NewGuid();
        var contribB = Guid.NewGuid();
        var seededSessionA = Guid.NewGuid();
        var seededSessionB = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        var validEvidenceJson = JsonSerializer.Serialize(new MapContributionLocationEvidence(
            6.9271, 79.8612, 6.9271, 79.8612, 5.0, now, now));
        await fixture.ExecOwnerAsync($"""
            INSERT INTO andril_hobbies.map_attractions (attraction_id, name, latitude, longitude)
            VALUES
            ('{activeAttraction}', 'Harbour Point', 6.9271, 79.8612),
            ('{inactiveAttraction}', 'Closed Pier', 6.9300, 79.8500);
            INSERT INTO andril_hobbies.map_attraction_lifecycle (attraction_id, is_active, version, operation_sequence, last_receipt_id)
            VALUES
            ('{activeAttraction}', true, 0, 0, NULL),
            ('{inactiveAttraction}', false, 0, 0, NULL);
            INSERT INTO andril_hobbies.map_contribution_capture_sessions
            (session_id, owner_hobbies_module_profile_id, attraction_id, started_at_utc)
            VALUES
            ('{seededSessionA}', '{ownerA}', '{activeAttraction}', '{now:O}'),
            ('{seededSessionB}', '{ownerB}', '{activeAttraction}', '{now:O}');
            INSERT INTO andril_hobbies.map_contributions
            (contribution_id, owner_hobbies_module_profile_id, attraction_id, capture_session_id, private_photo_storage_object_key, description, location_evidence, submitted_at_utc, moderation_status)
            VALUES
            ('{contribA}', '{ownerA}', '{activeAttraction}', '{seededSessionA}', 'map/a.jpg', 'A', '{validEvidenceJson}'::jsonb, '{now:O}', 1),
            ('{contribB}', '{ownerB}', '{activeAttraction}', '{seededSessionB}', 'map/b.jpg', 'B', '{validEvidenceJson}'::jsonb, '{now:O}', 1);
            GRANT USAGE ON SCHEMA andril_hobbies TO "{fixture.RuntimeRole}";
            GRANT SELECT ON andril_hobbies.map_attractions, andril_hobbies.map_attraction_lifecycle TO "{fixture.RuntimeRole}";
            GRANT SELECT, INSERT, UPDATE ON andril_hobbies.map_contribution_capture_sessions TO "{fixture.RuntimeRole}";
            GRANT SELECT ON andril_hobbies.map_contributions TO "{fixture.RuntimeRole}";
            """);

        var actor = new MutableHobbiesActor(ownerA);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(
        [
            new("Hobbies:Map:Enabled", "true"),
            new("Hobbies:Map:RuntimeRole", fixture.RuntimeRole),
            new("Hobbies:Map:ConnectionString", fixture.RuntimeConnection)
        ]);
        builder.Services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, TestAuthHandler>("Test", _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddVerifiedHobbiesMap(builder.Configuration);
        builder.Services.AddSingleton<IGalleryActorContext>(actor);
        builder.Services.AddSingleton<IMapCaptureSessionAccessReader>(new FixedMapAccessReader(ownerA));

        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapVerifiedHobbiesMap();
        await app.StartAsync();

        // Direct attraction access reader check: active -> true, inactive/missing -> false.
        using (var scope = app.Services.CreateScope())
        {
            var accessReader = scope.ServiceProvider.GetRequiredService<IMapContributionAttractionAccessReader>();
            Assert.True(await accessReader.IsEligibleForContributionAsync(activeAttraction, ownerA));
            Assert.False(await accessReader.IsEligibleForContributionAsync(inactiveAttraction, ownerA));
            Assert.False(await accessReader.IsEligibleForContributionAsync(Guid.NewGuid(), ownerA));
            Assert.False(await accessReader.IsEligibleForContributionAsync(activeAttraction, Guid.Empty));
        }

        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Profile-Id", ownerB.ToString());

        // Start + complete capture session for active attraction.
        using var startRes = await client.PostAsJsonAsync("/api/v1/hobbies/map/capture-sessions", new { attractionId = activeAttraction });
        Assert.Equal(HttpStatusCode.OK, startRes.StatusCode);
        var started = await startRes.Content.ReadFromJsonAsync<StartSessionResponse>();
        Assert.NotNull(started);
        Assert.NotEqual(Guid.Empty, started.SessionId);

        using var completeRes = await client.PostAsJsonAsync(
            $"/api/v1/hobbies/map/capture-sessions/{started.SessionId}/complete",
            new { attractionId = activeAttraction });
        Assert.Equal(HttpStatusCode.NoContent, completeRes.StatusCode);

        // Inactive attraction capture start -> denied (403).
        using var inactiveStart = await client.PostAsJsonAsync("/api/v1/hobbies/map/capture-sessions", new { attractionId = inactiveAttraction });
        Assert.Equal(HttpStatusCode.Forbidden, inactiveStart.StatusCode);

        // Discovery remains fail-closed empty under default visibility reader.
        using var discoverRes = await client.GetAsync("/api/v1/hobbies/map/attractions");
        Assert.Equal(HttpStatusCode.OK, discoverRes.StatusCode);
        var discovered = await discoverRes.Content.ReadFromJsonAsync<MapAttractionDiscoveryItem[]>();
        Assert.NotNull(discovered);
        Assert.Empty(discovered);

        // Owner contribution status is isolated from ownerB.
        using var ownStatus = await client.GetAsync($"/api/v1/hobbies/map/contributions/{contribA}");
        Assert.Equal(HttpStatusCode.OK, ownStatus.StatusCode);
        using var foreignStatus = await client.GetAsync($"/api/v1/hobbies/map/contributions/{contribB}");
        Assert.Equal(HttpStatusCode.NotFound, foreignStatus.StatusCode);

        // Non-positive accuracy rejected (400) rather than fabricating 10.0m, and unverified photo fails closed (403).
        using var badAccuracy = await client.PostAsJsonAsync("/api/v1/hobbies/map/contributions", new
        {
            attractionId = activeAttraction,
            captureSessionId = started.SessionId,
            latitude = 6.9271,
            longitude = 79.8612,
            accuracyMeters = 0.0,
            capturedAtUtc = now,
            privatePhotoStorageObjectKey = "map/photo.jpg",
            description = "Invalid precision"
        });
        Assert.Equal(HttpStatusCode.BadRequest, badAccuracy.StatusCode);

        using var failClosedSubmit = await client.PostAsJsonAsync("/api/v1/hobbies/map/contributions", new
        {
            attractionId = activeAttraction,
            captureSessionId = started.SessionId,
            latitude = 6.9271,
            longitude = 79.8612,
            accuracyMeters = 5.0,
            capturedAtUtc = now,
            privatePhotoStorageObjectKey = "map/photo.jpg",
            description = "Unverified camera photo"
        });
        Assert.Equal(HttpStatusCode.Forbidden, failClosedSubmit.StatusCode);
    }

    private sealed record StartSessionResponse(Guid SessionId, Guid AttractionId, DateTimeOffset StartedAtUtc, DateTimeOffset? CompletedAtUtc);

    private sealed class MutableHobbiesActor(Guid profileId) : IGalleryActorContext
    {
        public GalleryActor? Current { get; set; } = new(profileId, "Hobbies", true);
    }

    private sealed class FixedMapAccessReader(Guid profileId) : IMapCaptureSessionAccessReader
    {
        public Task<Guid?> ResolveAuthorizedProfileIdAsync(Guid attractionId, CancellationToken cancellationToken = default)
            => Task.FromResult<Guid?>(attractionId == Guid.Empty ? null : profileId);
    }

    private sealed class TestAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var identity = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()),
                new Claim("sub", Guid.NewGuid().ToString())
            ], Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
        }
    }
}
