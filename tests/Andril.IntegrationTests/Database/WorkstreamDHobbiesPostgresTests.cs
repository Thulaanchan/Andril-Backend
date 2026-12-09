using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using Andril.API.Authentication;
using Andril.API.Authorization.Admin;
using Andril.API.Extensions;
using Andril.Common.Accounts.Onboarding;
using Andril.Common.Accounts.Policies;
using Andril.Common.Accounts.Profiles;
using Andril.Economy.FlightPoints;
using Andril.Groups.Entities;
using Andril.Groups.Policies;
using Andril.Hobbies.Connections;
using Andril.Hobbies.Interfaces;
using Andril.Hobbies.Map.Contributions;
using Andril.Hobbies.Map.LocationValidation;
using Andril.Hobbies.Map.Places;
using Andril.Hobbies.Preferences;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Common;
using Andril.Persistence.Repositories.Groups;
using Andril.Persistence.Repositories.Hobbies;
using Andril.Shared.Authentication;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;

namespace Andril.IntegrationTests.Database;

public sealed class WorkstreamDHobbiesPostgresTests
{
    [Fact]
    public async Task HobbiesCommunityDbContext_HasNoPendingModelChanges()
    {
        var options = new DbContextOptionsBuilder<HobbiesCommunityDbContext>()
            .UseNpgsql("Host=localhost;Database=andril_offline_model_check")
            .Options;
        await using var db = new HobbiesCommunityDbContext(options);
        Assert.False(db.Database.HasPendingModelChanges());
    }

    [LocalPostgresFact]
    public async Task HobbiesCommunity_PreferencesPeopleDiscoveryAndConnections_EnforceC04AndRestrictedRoleRls()
    {
        await using var groupsDb = await SharedGroupsDatabase.CreateAsync();
        await using (var commOwner = new HobbiesCommunityDbContext(
            new DbContextOptionsBuilder<HobbiesCommunityDbContext>().UseNpgsql(groupsDb.Database.ConnectionString).Options))
        {
            await commOwner.Database.MigrateAsync();
        }

        var actorA = await groupsDb.SeedAsync("hobbies");
        var actorB = await groupsDb.SeedAsync("hobbies");
        var actorIncomplete = await groupsDb.SeedAsync("hobbies");

        var communityRole = "hobbies_comm_" + Guid.NewGuid().ToString("N");
        try
        {
            await using (var acct = groupsDb.Database.OpenAccounts())
            {
                await using (var seedTx = await acct.Database.BeginTransactionAsync())
                {
                    foreach (var (actor, displayName, bio) in new[]
                    {
                        (actorA, "Alpha Explorer", "Hiking and sketching"),
                        (actorB, "Bravo Painter", "Watercolors outdoors"),
                        (actorIncomplete, (string?)null, "Hobbyist bio")
                    })
                    {
                        await acct.Database.ExecuteSqlInterpolatedAsync($"""
                            SELECT set_config('andril.account', {actor.Account.ToString()}, true),
                                   set_config('andril.subject', {actor.Subject.ToString()}, true),
                                   set_config('andril.module', 'hobbies', true),
                                   set_config('andril.hobbies_profile', {actor.Profile.ToString()}, true)
                            """);
                        var updated = await acct.Database.ExecuteSqlInterpolatedAsync($"""
                            UPDATE andril_identity.private_module_profiles
                            SET display_name = {displayName}, bio = {bio}, visibility = 'private'
                            WHERE id = {actor.Profile} AND module = 'hobbies'
                            """);
                        Assert.Equal(1, updated);
                    }

                    await acct.Database.ExecuteSqlInterpolatedAsync($"""
                        SELECT set_config('andril.hobbies_profile', {actorIncomplete.Profile.ToString()}, true)
                        """);
                    await acct.Database.ExecuteSqlInterpolatedAsync($"""
                        INSERT INTO andril_hobbies.hobby_preferences
                        (owner_profile_id, interests_json, activity_style, is_discoverable_for_connections, revision, updated_at_utc)
                        VALUES ({actorIncomplete.Profile}, '["Cycling"]'::jsonb, 'Solo', true, 1, now())
                        """);
                    await seedTx.CommitAsync();
                }

                await acct.Database.ExecuteSqlRawAsync($"""
                    CREATE ROLE "{communityRole}" NOLOGIN NOINHERIT NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE;
                    GRANT "{communityRole}" TO CURRENT_USER;
                    """);
                await acct.Database.ExecuteSqlRawAsync(HobbiesCommunityRuntimePermissions.GrantSql(communityRole));
            }

            // C04 enforcement in Hobbies Clubs scope: incomplete actor fails closed, complete actor succeeds.
            await using (var scopeAccounts = groupsDb.Database.OpenAccounts())
            {
                var incompleteScope = new GroupsPostgresScope(
                    scopeAccounts,
                    groupsDb.Options(),
                    new FullFixtureProfileService(new PrivateProfileRepository(scopeAccounts), actorIncomplete.Account),
                    actorIncomplete,
                    groupsDb.Role,
                    new HashSet<string>(["hobbies"], StringComparer.Ordinal),
                    enforceHobbiesC04Completion: true);
                await Assert.ThrowsAsync<ProfileAccessDeniedException>(() =>
                    incompleteScope.ExecuteAsync("hobbies", (_, _, _) => Task.FromResult(1), CancellationToken.None));

                var completeScope = new GroupsPostgresScope(
                    scopeAccounts,
                    groupsDb.Options(),
                    new FullFixtureProfileService(new PrivateProfileRepository(scopeAccounts), actorA.Account),
                    actorA,
                    groupsDb.Role,
                    new HashSet<string>(["hobbies"], StringComparer.Ordinal),
                    enforceHobbiesC04Completion: true);
                var club = await new PostgresGroupEntryRepository(completeScope)
                    .CreateAsync(new GroupModuleScope("hobbies", GroupKind.Club), new GroupSettings("Sketch Club", "Outdoor art", true, "public"), CancellationToken.None);
                Assert.NotEqual(Guid.Empty, club.Id);
            }

            var currentActor = new MutableTestActor(actorA);
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Configuration.AddInMemoryCollection(
            [
                new("Hobbies:Community:Enabled", "true"),
                new("Hobbies:Community:RuntimeRole", communityRole),
                new("Hobbies:Community:ConnectionString", groupsDb.Database.ConnectionString)
            ]);
            builder.Services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, DynamicTestAuthHandler>("Test", _ => { });
            builder.Services.AddAuthorization();
            builder.Services.AddSingleton(TimeProvider.System);
            builder.Services.AddSingleton<MutableTestActor>(currentActor);
            builder.Services.AddScoped<ICurrentUser>(sp => sp.GetRequiredService<MutableTestActor>());
            builder.Services.AddScoped<IOnboardingIdentity>(sp => sp.GetRequiredService<MutableTestActor>());
            builder.Services.AddScoped<IGalleryActorContext>(sp => new GalleryActorBridge(sp.GetRequiredService<MutableTestActor>()));
            builder.Services.AddVerifiedHobbiesCommunity(builder.Configuration);

            await using var app = builder.Build();
            app.UseAuthentication();
            app.Use(async (ctx, next) =>
            {
                var actor = ctx.RequestServices.GetRequiredService<MutableTestActor>().Current;
                ctx.Features.Set(new ConfirmedIdentityFeature(actor.Subject));
                await next();
            });
            app.UseAuthorization();
            app.MapVerifiedHobbiesCommunity();
            await app.StartAsync();

            using var client = app.GetTestClient();

            // Save preferences for A and B under restricted role RLS.
            using var putA = await client.PutAsJsonAsync("/api/v1/hobbies/preferences", new
            {
                interests = new[] { "Sketching", "Hiking" },
                activityStyle = "Weekend group",
                isDiscoverableForConnections = true,
                expectedRevision = 0L
            });
            Assert.Equal(HttpStatusCode.OK, putA.StatusCode);

            currentActor.Set(actorB);
            using var putB = await client.PutAsJsonAsync("/api/v1/hobbies/preferences", new
            {
                interests = new[] { "Watercolor", "Architecture" },
                activityStyle = "Morning walks",
                isDiscoverableForConnections = true,
                expectedRevision = 0L
            });
            Assert.Equal(HttpStatusCode.OK, putB.StatusCode);

            // Verify the GET preference projection is independently scoped to
            // the current Hobbies profile after both actors have written.
            currentActor.Set(actorA);
            using var readA = await client.GetAsync("/api/v1/hobbies/preferences");
            Assert.Equal(HttpStatusCode.OK, readA.StatusCode);
            using var prefA = JsonDocument.Parse(await readA.Content.ReadAsStringAsync());
            Assert.Contains("Sketching", prefA.RootElement.GetRawText());
            Assert.DoesNotContain("Watercolor", prefA.RootElement.GetRawText());
            currentActor.Set(actorB);
            using var readB = await client.GetAsync("/api/v1/hobbies/preferences");
            Assert.Equal(HttpStatusCode.OK, readB.StatusCode);
            using var prefB = JsonDocument.Parse(await readB.Content.ReadAsStringAsync());
            Assert.Contains("Watercolor", prefB.RootElement.GetRawText());
            Assert.DoesNotContain("Sketching", prefB.RootElement.GetRawText());

            // Actor A discovers B, never self (A) and never incomplete C04 profile.
            currentActor.Set(actorA);
            using var peopleRes = await client.GetAsync("/api/v1/hobbies/people");
            Assert.Equal(HttpStatusCode.OK, peopleRes.StatusCode);
            var peopleDoc = await peopleRes.Content.ReadFromJsonAsync<PeopleResponse>();
            Assert.NotNull(peopleDoc);
            Assert.Single(peopleDoc.People, p => p.ProfileId == actorB.Profile);
            Assert.DoesNotContain(peopleDoc.People, p => p.ProfileId == actorA.Profile || p.ProfileId == actorIncomplete.Profile);

            // Connection request A -> B, accepted by B.
            using var reqRes = await client.PostAsJsonAsync("/api/v1/hobbies/connections", new { targetProfileId = actorB.Profile });
            Assert.Equal(HttpStatusCode.OK, reqRes.StatusCode);
            var createdConn = await reqRes.Content.ReadFromJsonAsync<HobbiesConnectionDto>();
            Assert.NotNull(createdConn);
            Assert.Equal(HobbiesConnectionStatus.Pending, createdConn.Status);

            currentActor.Set(actorB);
            using var accRes = await client.PostAsJsonAsync($"/api/v1/hobbies/connections/{createdConn.Id}/action",
                new { action = HobbiesConnectionAction.Accept, expectedRevision = createdConn.Revision });
            Assert.Equal(HttpStatusCode.OK, accRes.StatusCode);
            var acceptedConn = await accRes.Content.ReadFromJsonAsync<HobbiesConnectionDto>();
            Assert.NotNull(acceptedConn);
            Assert.Equal(HobbiesConnectionStatus.Accepted, acceptedConn.Status);

            // Verify both participants can list the committed connection,
            // with the exact committed connection identifier.
            foreach (var participant in new[] { actorA, actorB })
            {
                currentActor.Set(participant);
                using var list = await client.GetAsync("/api/v1/hobbies/connections");
                Assert.Equal(HttpStatusCode.OK, list.StatusCode);
                using var payload = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
                var connection = Assert.Single(payload.RootElement.GetProperty("connections").EnumerateArray());
                Assert.Equal(createdConn.Id, connection.GetProperty("id").GetGuid());
            }

            // Blocking B in Hobbies suppresses B from A's discovery.
            await using (var blkDb = groupsDb.Database.OpenAccounts())
            await using (var blkTx = await blkDb.Database.BeginTransactionAsync())
            {
                await blkDb.Database.ExecuteSqlInterpolatedAsync($"""
                    SELECT set_config('andril.subject', {actorA.Subject.ToString()}, true),
                           set_config('andril.account', {actorA.Account.ToString()}, true),
                           set_config('andril.module', 'hobbies', true)
                    """);
                Assert.True(await blkDb.Database.SqlQuery<bool>(
                    $"SELECT andril_groups.write_authority('hobbies', {actorB.Profile}, 'block', true) AS \"Value\"").SingleAsync());
                await blkTx.CommitAsync();
            }

            currentActor.Set(actorA);
            using var blockedRes = await client.GetAsync("/api/v1/hobbies/people");
            Assert.Equal(HttpStatusCode.OK, blockedRes.StatusCode);
            var afterBlock = await blockedRes.Content.ReadFromJsonAsync<PeopleResponse>();
            Assert.NotNull(afterBlock);
            Assert.DoesNotContain(afterBlock.People, p => p.ProfileId == actorB.Profile);
        }
        finally
        {
            await groupsDb.Database.DropRuntimeRoleAsync(communityRole);
        }
    }

    [LocalPostgresFact]
    public async Task HobbiesMapVisibilityModerationAndFlightPoints_WorkEndToEndOnPostgres()
    {
        await using var fixture = await WorkstreamBRestrictedRolePostgresTests.RestrictedFixture.CreateAsync();
        await using (var mapDb = fixture.OpenMap(fixture.OwnerConnection))
            await mapDb.Database.MigrateAsync();

        var ownerA = Guid.NewGuid();
        var ownerB = Guid.NewGuid();
        var reviewerId = Guid.NewGuid();
        var activeAttraction = Guid.NewGuid();
        var inactiveAttraction = Guid.NewGuid();
        var sessionA = Guid.NewGuid();
        var contribApproved = Guid.NewGuid();
        var mediaId = Guid.NewGuid();
        var decisionId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var evidenceJson = JsonSerializer.Serialize(new MapContributionLocationEvidence(6.9271, 79.8612, 6.9271, 79.8612, 5.0, now, now));

        await fixture.ExecOwnerAsync($"""
            BEGIN;
            INSERT INTO andril_hobbies.map_attractions (attraction_id, name, latitude, longitude)
            VALUES
            ('{activeAttraction}', 'Beacon Hill', 6.9271, 79.8612),
            ('{inactiveAttraction}', 'Hidden Cove', 6.9350, 79.8550);
            INSERT INTO andril_hobbies.map_attraction_lifecycle (attraction_id, is_active, version, operation_sequence, last_receipt_id)
            VALUES
            ('{activeAttraction}', true, 0, 0, NULL),
            ('{inactiveAttraction}', false, 0, 0, NULL);
            INSERT INTO andril_hobbies.map_contribution_capture_sessions
            (session_id, owner_hobbies_module_profile_id, attraction_id, started_at_utc, completed_at_utc)
            VALUES ('{sessionA}', '{ownerA}', '{activeAttraction}', '{now.AddMinutes(-2):O}', '{now.AddMinutes(-1):O}');
            INSERT INTO andril_hobbies.map_contributions
            (contribution_id, owner_hobbies_module_profile_id, attraction_id, capture_session_id, private_photo_storage_object_key, description, location_evidence, submitted_at_utc, moderation_status)
            VALUES ('{contribApproved}', '{ownerA}', '{activeAttraction}', '{sessionA}', 'map/a.jpg', 'Sunrise', '{evidenceJson}'::jsonb, '{now:O}', 1);
            INSERT INTO andril_hobbies.map_private_media
            (media_id, subject_id, profile_id, attraction_id, session_id, capture_challenge, reserved_at, upload_expires_at, private_reference, version, sha256, captured_at, finalized_at)
            VALUES ('{mediaId}', '{reviewerId}', '{ownerA}', '{activeAttraction}', '{sessionA}', '{Guid.NewGuid()}', '{now.AddSeconds(-30):O}', '{now.AddSeconds(60):O}', 'map/a.jpg', 'v1', '{new string('A', 64)}', '{now.AddSeconds(-5):O}', '{now:O}');
            INSERT INTO andril_hobbies.map_moderation_receipts
            (decision_id, contribution_id, attraction_id, profile_id, session_id, reviewer_subject, action, expected_revision, revision, decided_at, media_id)
            VALUES ('{decisionId}', '{contribApproved}', '{activeAttraction}', '{ownerA}', '{sessionA}', '{reviewerId}', 1, 0, 1, '{now:O}', '{mediaId}');
            INSERT INTO andril_hobbies.map_moderation_audit (decision_id) VALUES ('{decisionId}');
            COMMIT;
            GRANT USAGE ON SCHEMA andril_hobbies TO "{fixture.RuntimeRole}";
            GRANT SELECT ON andril_hobbies.map_attractions, andril_hobbies.map_attraction_lifecycle, andril_hobbies.map_private_media TO "{fixture.RuntimeRole}";
            GRANT SELECT, INSERT, UPDATE ON andril_hobbies.map_attraction_lifecycle, andril_hobbies.map_attraction_lifecycle_receipts, andril_hobbies.map_attraction_lifecycle_audit TO "{fixture.RuntimeRole}";
            GRANT SELECT ON andril_hobbies.map_contributions, andril_hobbies.map_contribution_capture_sessions, andril_hobbies.map_moderation_receipts, andril_hobbies.map_moderation_audit TO "{fixture.RuntimeRole}";
            GRANT SELECT, INSERT ON andril_hobbies.flight_point_ledger TO "{fixture.RuntimeRole}";
            """);

        var currentActor = new MutableTestActor(new(Guid.NewGuid(), reviewerId, ownerA));
        var adminReader = new MutableAdminReader { Permitted = true };

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(
        [
            new("Hobbies:Map:Enabled", "true"),
            new("Hobbies:Map:EnableDiscoveryVisibility", "true"),
            new("Hobbies:Map:Moderation:Enabled", "true"),
            new("Hobbies:Map:Moderation:RequiredPermission", "hobbies.map.moderation"),
            new("Hobbies:Map:FlightPoints:Enabled", "true"),
            new("Hobbies:Map:RuntimeRole", fixture.RuntimeRole),
            new("Hobbies:Map:ConnectionString", fixture.RuntimeConnection)
        ]);
        builder.Services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, DynamicTestAuthHandler>("Test", _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton(currentActor);
        builder.Services.AddScoped<ICurrentUser>(sp => sp.GetRequiredService<MutableTestActor>());
        builder.Services.AddScoped<IOnboardingIdentity>(sp => sp.GetRequiredService<MutableTestActor>());
        builder.Services.AddSingleton<IAdminPermissionReader>(adminReader);
        builder.Services.AddVerifiedHobbiesMap(builder.Configuration);
        builder.Services.AddVerifiedHobbiesFlightPoints(builder.Configuration);
        builder.Services.AddScoped<IGalleryActorContext>(sp => new GalleryActorBridge(sp.GetRequiredService<MutableTestActor>()));
        builder.Services.AddScoped<IMapCaptureSessionAccessReader>(sp =>
            new ActorCaptureAccess(sp.GetRequiredService<MutableTestActor>()));
        builder.Services.AddScoped<IMapSubmissionTransactionAuthorization>(sp =>
            new StaticSubmissionTxAuth(sp.GetRequiredService<MutableTestActor>()));

        await using var app = builder.Build();
        app.UseAuthentication();
        app.Use(async (ctx, next) =>
        {
            var actor = ctx.RequestServices.GetRequiredService<MutableTestActor>().Current;
            ctx.Features.Set(new ConfirmedIdentityFeature(actor.Subject));
            await next();
        });
        app.UseAuthorization();
        app.MapVerifiedHobbiesMap();
        app.MapVerifiedHobbiesFlightPoints();
        await app.StartAsync();

        using var client = app.GetTestClient();

        // 1. Visibility reader exposes only active attractions initially.
        using (var visRes = await client.GetAsync("/api/v1/hobbies/map/attractions"))
        {
            Assert.Equal(HttpStatusCode.OK, visRes.StatusCode);
            var attractions = await visRes.Content.ReadFromJsonAsync<MapAttractionDiscoveryItem[]>();
            Assert.NotNull(attractions);
            Assert.Contains(attractions, a => a.AttractionId == activeAttraction);
            Assert.DoesNotContain(attractions, a => a.AttractionId == inactiveAttraction);
        }

        // 2. Moderation attraction lifecycle denies unpermitted admin (403), succeeds when permitted, and visibility updates immediately.
        adminReader.Permitted = false;
        using (var deniedMod = await client.PostAsJsonAsync($"/api/v1/hobbies/map/moderation/attractions/{inactiveAttraction}/lifecycle",
            new { requestId = Guid.NewGuid(), isActive = true, expectedVersion = 0L }))
        {
            Assert.Equal(HttpStatusCode.Forbidden, deniedMod.StatusCode);
        }

        adminReader.Permitted = true;
        using (var allowMod = await client.PostAsJsonAsync($"/api/v1/hobbies/map/moderation/attractions/{inactiveAttraction}/lifecycle",
            new { requestId = Guid.NewGuid(), isActive = true, expectedVersion = 0L }))
        {
            Assert.Equal(HttpStatusCode.OK, allowMod.StatusCode);
        }

        using (var visAfter = await client.GetAsync("/api/v1/hobbies/map/attractions"))
        {
            Assert.Equal(HttpStatusCode.OK, visAfter.StatusCode);
            var attractionsAfter = await visAfter.Content.ReadFromJsonAsync<MapAttractionDiscoveryItem[]>();
            Assert.NotNull(attractionsAfter);
            Assert.Contains(attractionsAfter, a => a.AttractionId == inactiveAttraction);
        }

        // 3. Flight Points claim awards +5/+10 (15), is idempotent on retry, and blocks cross-owner claim.
        using (var claimRes = await client.PostAsJsonAsync(
            $"/api/v1/hobbies/flight-points/contributions/{contribApproved}/claim",
            new { attractionId = activeAttraction }))
        {
            Assert.Equal(HttpStatusCode.OK, claimRes.StatusCode);
            var granted = await claimRes.Content.ReadFromJsonAsync<FlightPointsClaimResponse>();
            Assert.NotNull(granted);
            Assert.Equal("Granted", granted.Outcome);
            Assert.Equal(15, granted.PointsAwarded);
            Assert.True(granted.IncludesFirstExplorerBonus);
            Assert.Equal(15, granted.NetBalance);
        }

        using (var replayRes = await client.PostAsJsonAsync(
            $"/api/v1/hobbies/flight-points/contributions/{contribApproved}/claim",
            new { attractionId = activeAttraction }))
        {
            Assert.Equal(HttpStatusCode.OK, replayRes.StatusCode);
            var replay = await replayRes.Content.ReadFromJsonAsync<FlightPointsClaimResponse>();
            Assert.NotNull(replay);
            Assert.Equal("AlreadyGranted", replay.Outcome);
            Assert.Equal(15, replay.NetBalance);
        }

        using (var balRes = await client.GetAsync("/api/v1/hobbies/flight-points/balance"))
        {
            Assert.Equal(HttpStatusCode.OK, balRes.StatusCode);
            var bal = await balRes.Content.ReadFromJsonAsync<BalanceResponse>();
            Assert.Equal(15, bal?.NetBalance);
        }

        currentActor.Set(new(Guid.NewGuid(), Guid.NewGuid(), ownerB));
        using (var crossOwnerRes = await client.PostAsJsonAsync(
            $"/api/v1/hobbies/flight-points/contributions/{contribApproved}/claim",
            new { attractionId = activeAttraction }))
        {
            Assert.Equal(HttpStatusCode.Forbidden, crossOwnerRes.StatusCode);
        }
    }

    private sealed record PeopleResponse(HobbiesDiscoveryCardDto[] People);
    private sealed record FlightPointsClaimResponse(string Outcome, int PointsAwarded, bool IncludesFirstExplorerBonus, long? NetBalance);
    private sealed record BalanceResponse(long NetBalance);

    private sealed class FullFixtureProfileService(PrivateProfileRepository repository, Guid account) : IPrivateProfileService
    {
        public Task<T> WithAuthorizedProfileAsync<T>(string module, Func<PrivateProfileDto, Task<T>> action, CancellationToken token) =>
            repository.WithAuthorizedProfileAsync(account, module, _ => { },
                profile => action(new PrivateProfileDto(profile.Id, profile.Module, profile.CreatedAtUtc)
                {
                    DisplayName = profile.DisplayName,
                    Bio = profile.Bio,
                    Visibility = profile.Visibility
                }), token);
        public Task<PrivateProfileDto> GetAsync(string module, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<PrivateProfileDto> CreateAsync(string module, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class MutableTestActor(SharedGroupsDatabase.Actor initial) : ICurrentUser, IOnboardingIdentity
    {
        public SharedGroupsDatabase.Actor Current { get; private set; } = initial;
        public void Set(SharedGroupsDatabase.Actor next) => Current = next;
        public bool IsAuthenticated => true;
        public Guid? UserId => Current.Subject;
        public bool IsConfirmedFor(Guid subject) => subject == Current.Subject;
    }

    private sealed class GalleryActorBridge(MutableTestActor actor) : IGalleryActorContext
    {
        public GalleryActor? Current => new(actor.Current.Profile, "Hobbies", true);
    }

    private sealed class ActorCaptureAccess(MutableTestActor actor) : IMapCaptureSessionAccessReader
    {
        public Task<Guid?> ResolveAuthorizedProfileIdAsync(Guid attractionId, CancellationToken cancellationToken = default) =>
            Task.FromResult<Guid?>(attractionId == Guid.Empty ? null : actor.Current.Profile);
    }

    private sealed class StaticSubmissionTxAuth(MutableTestActor actor) : IMapSubmissionTransactionAuthorization
    {
        public Task<Guid?> ResolveActiveHobbiesOwnerAsync(System.Data.Common.DbConnection connection, System.Data.Common.DbTransaction transaction,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<Guid?>(actor.Current.Profile == Guid.Empty ? null : actor.Current.Profile);
    }

    private sealed class MutableAdminReader : IAdminPermissionReader
    {
        public bool Permitted { get; set; }
        public Task<bool> HasPermissionAsync(string subjectId, string permission, string? moduleScope = null,
            CancellationToken cancellationToken = default) => Task.FromResult(Permitted);
    }

    private sealed class DynamicTestAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder,
        MutableTestActor actor)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var identity = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, actor.Current.Subject.ToString("D")),
                new Claim("sub", actor.Current.Subject.ToString("D")),
                new Claim("role", "authenticated"),
                new Claim("is_anonymous", "false")
            ], Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
        }
    }
}
