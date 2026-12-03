using System.Data.Common;
using Andril.Economy.FlightPoints;
using Andril.Hobbies.Interfaces;
using Andril.Hobbies.Map.Contributions;
using Andril.Persistence.Configurations;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Hobbies;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Xunit;

namespace Andril.IntegrationTests.Database;

public sealed class FlightPointsGrantAtomicityPostgresTests
{
    [LocalPostgresFact]
    public async Task ConcurrentSameContributionAndReplayCreditExactlyOnce()
    {
        await using var store = await SocialLifecycleDatabase.CreateAsync();
        var connStr = store.Database.ConnectionString;
        await MigrateMapAsync(connStr);

        var owner = Guid.NewGuid();
        var attraction = Guid.NewGuid();
        var contribution = Guid.NewGuid();
        await SeedApprovedContributionAsync(connStr, owner, attraction, contribution);

        var factory = new TestMapDbContextFactory(connStr);
        var auth = new StubSubmissionAuth(owner);
        var actor = new StubActorContext(owner);

        var t1 = new FlightPointsRewardProducerService(factory, auth, actor).ClaimApprovedContributionRewardAsync(attraction, contribution);
        var t2 = new FlightPointsRewardProducerService(factory, auth, actor).ClaimApprovedContributionRewardAsync(attraction, contribution);
        var results = await Task.WhenAll(t1, t2);

        Assert.Single(results, r => r.Outcome == FlightPointsGrantOutcome.Granted && r.PointsAwarded == 15 && r.IncludesFirstExplorerBonus);
        Assert.Single(results, r => r.Outcome == FlightPointsGrantOutcome.AlreadyGranted);

        var replay = await new FlightPointsRewardProducerService(factory, auth, actor).ClaimApprovedContributionRewardAsync(attraction, contribution);
        Assert.Equal(FlightPointsGrantOutcome.AlreadyGranted, replay.Outcome);
        Assert.Equal(15L, replay.NetBalance);
    }

    [LocalPostgresFact]
    public async Task ConcurrentOwnersReceiveBaseRewardsAndOnlyOneExplorerWithoutForeignLedgerReads()
    {
        await using var store = await SocialLifecycleDatabase.CreateAsync();
        var connStr = store.Database.ConnectionString;
        await MigrateMapAsync(connStr);

        var ownerA = Guid.NewGuid();
        var ownerB = Guid.NewGuid();
        var attraction = Guid.NewGuid();
        var contribA = Guid.NewGuid();
        var contribB = Guid.NewGuid();
        await SeedApprovedContributionAsync(connStr, ownerA, attraction, contribA);
        await SeedApprovedContributionAsync(connStr, ownerB, attraction, contribB);

        var factory = new TestMapDbContextFactory(connStr);
        var resA = new FlightPointsRewardProducerService(factory, new StubSubmissionAuth(ownerA), new StubActorContext(ownerA))
            .ClaimApprovedContributionRewardAsync(attraction, contribA);
        var resB = new FlightPointsRewardProducerService(factory, new StubSubmissionAuth(ownerB), new StubActorContext(ownerB))
            .ClaimApprovedContributionRewardAsync(attraction, contribB);
        var results = await Task.WhenAll(resA, resB);

        Assert.All(results, r => Assert.Equal(FlightPointsGrantOutcome.Granted, r.Outcome));
        Assert.Single(results, r => r.IncludesFirstExplorerBonus && r.PointsAwarded == 15);
        Assert.Single(results, r => !r.IncludesFirstExplorerBonus && r.PointsAwarded == 5);
    }

    [LocalPostgresFact]
    public async Task ForeignClaimAndRevokedAuthorityCannotCommitEitherRewardComponent()
    {
        await using var store = await SocialLifecycleDatabase.CreateAsync();
        var connStr = store.Database.ConnectionString;
        await MigrateMapAsync(connStr);

        var owner = Guid.NewGuid();
        var stranger = Guid.NewGuid();
        var attraction = Guid.NewGuid();
        var contribution = Guid.NewGuid();
        await SeedApprovedContributionAsync(connStr, owner, attraction, contribution);

        var factory = new TestMapDbContextFactory(connStr);
        var foreignResult = await new FlightPointsRewardProducerService(factory, new StubSubmissionAuth(stranger), new StubActorContext(stranger))
            .ClaimApprovedContributionRewardAsync(attraction, contribution);
        Assert.Equal(FlightPointsGrantOutcome.Ineligible, foreignResult.Outcome);

        var revokedResult = await new FlightPointsRewardProducerService(factory, new StubSubmissionAuth(owner), new StubActorContext(owner, active: false))
            .ClaimApprovedContributionRewardAsync(attraction, contribution);
        Assert.Equal(FlightPointsGrantOutcome.Denied, revokedResult.Outcome);

        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync();
        await using var countCmd = new NpgsqlCommand("SELECT COUNT(*) FROM andril_hobbies.flight_point_ledger", conn);
        Assert.Equal(0L, (long)(await countCmd.ExecuteScalarAsync())!);
    }

    [LocalPostgresFact]
    public async Task UpgradeRefusesLegacyDuplicateGrantsWithoutRewritingTheLedger()
    {
        await using var store = await SocialLifecycleDatabase.CreateAsync();
        var connStr = store.Database.ConnectionString;
        var options = new DbContextOptionsBuilder<HobbiesMapDbContext>()
            .UseNpgsql(connStr, HobbiesDatabaseOptions.ConfigureMapHistory)
            .Options;

        await using (var pre = new HobbiesMapDbContext(options))
        {
            await pre.GetService<IMigrator>().MigrateAsync("20261202010100_HardenHobbiesMapAndFlightPointsSecurity");
        }

        var owner = Guid.NewGuid();
        var attraction = Guid.NewGuid();
        var contribution = Guid.NewGuid();
        await SeedApprovedContributionAsync(connStr, owner, attraction, contribution);

        await using (var conn = new NpgsqlConnection(connStr))
        {
            await conn.OpenAsync();
            for (var i = 0; i < 2; i++)
            {
                await using var ins = new NpgsqlCommand("""
                    INSERT INTO andril_hobbies.flight_point_ledger(
                        ledger_entry_id, owner_hobbies_module_profile_id, contribution_id, attraction_id,
                        entry_type, reward_type, points_delta, idempotency_key, reversed_entry_id, created_at_utc)
                    VALUES (@id, @owner, @contrib, @attr, 1, 1, 5, @key, NULL, CURRENT_TIMESTAMP)
                    """, conn);
                ins.Parameters.AddWithValue("id", Guid.NewGuid());
                ins.Parameters.AddWithValue("owner", owner);
                ins.Parameters.AddWithValue("contrib", contribution);
                ins.Parameters.AddWithValue("attr", attraction);
                ins.Parameters.AddWithValue("key", $"legacy-dup-{i}");
                await ins.ExecuteNonQueryAsync();
            }
        }

        await using (var post = new HobbiesMapDbContext(options))
        {
            await Assert.ThrowsAsync<PostgresException>(() => post.Database.MigrateAsync());
        }

        await using (var conn = new NpgsqlConnection(connStr))
        {
            await conn.OpenAsync();
            await using var countCmd = new NpgsqlCommand("SELECT COUNT(*) FROM andril_hobbies.flight_point_ledger", conn);
            Assert.Equal(2L, (long)(await countCmd.ExecuteScalarAsync())!);
        }
    }

    private static async Task MigrateMapAsync(string connectionString)
    {
        var options = new DbContextOptionsBuilder<HobbiesMapDbContext>()
            .UseNpgsql(connectionString, HobbiesDatabaseOptions.ConfigureMapHistory)
            .Options;
        await using var db = new HobbiesMapDbContext(options);
        await db.Database.MigrateAsync();
    }

    private static async Task SeedApprovedContributionAsync(string connectionString, Guid owner, Guid attraction, Guid contribution)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();
        var sessionId = Guid.NewGuid();
        var mediaId = Guid.NewGuid();
        var decisionId = Guid.NewGuid();
        var reviewerId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO andril_hobbies.map_attractions(attraction_id, name, latitude, longitude)
            VALUES (@attr, 'Attraction', 7.0, 80.0)
            ON CONFLICT (attraction_id) DO NOTHING;

            INSERT INTO andril_hobbies.map_contribution_capture_sessions(
                session_id, owner_hobbies_module_profile_id, attraction_id, started_at_utc, completed_at_utc)
            VALUES (@sess, @owner, @attr, @started, @completed);

            INSERT INTO andril_hobbies.map_contributions(
                contribution_id, attraction_id, owner_hobbies_module_profile_id, capture_session_id,
                location_evidence, private_photo_storage_object_key, description, moderation_status, submitted_at_utc)
            VALUES (
                @contrib, @attr, @owner, @sess,
                '{"UserLatitude":7.0,"UserLongitude":80.0,"AttractionLatitude":7.0,"AttractionLongitude":80.0,"HorizontalAccuracyMetres":10.0,"CaptureStartedAt":"2026-12-01T00:00:00Z","CaptureCompletedAt":"2026-12-01T00:01:00Z"}'::jsonb,
                @key, 'Approved photo', 1, @now);

            INSERT INTO andril_hobbies.map_private_media(
                media_id, subject_id, profile_id, attraction_id, session_id, capture_challenge,
                reserved_at, upload_expires_at, private_reference, version, sha256, captured_at, finalized_at)
            VALUES (
                @media, @reviewer, @owner, @attr, @sess, @challenge,
                @started, @expires, @key, 'v1', @sha, @completed, @now);

            INSERT INTO andril_hobbies.map_moderation_receipts(
                decision_id, contribution_id, attraction_id, profile_id, session_id,
                reviewer_subject, action, expected_revision, revision, decided_at, media_id)
            VALUES (
                @decision, @contrib, @attr, @owner, @sess,
                @reviewer, 1, 0, 1, @now, @media);

            INSERT INTO andril_hobbies.map_moderation_audit(decision_id) VALUES (@decision);
            """, conn);
        cmd.Parameters.AddWithValue("attr", attraction);
        cmd.Parameters.AddWithValue("owner", owner);
        cmd.Parameters.AddWithValue("sess", sessionId);
        cmd.Parameters.AddWithValue("contrib", contribution);
        cmd.Parameters.AddWithValue("key", $"hobbies/map/{owner:N}/{sessionId:N}.jpg");
        cmd.Parameters.AddWithValue("media", mediaId);
        cmd.Parameters.AddWithValue("decision", decisionId);
        cmd.Parameters.AddWithValue("reviewer", reviewerId);
        cmd.Parameters.AddWithValue("challenge", Guid.NewGuid());
        cmd.Parameters.AddWithValue("sha", new string('A', 64));
        cmd.Parameters.AddWithValue("started", now.AddMinutes(-2));
        cmd.Parameters.AddWithValue("completed", now.AddMinutes(-1));
        cmd.Parameters.AddWithValue("expires", now.AddMinutes(-1));
        cmd.Parameters.AddWithValue("now", now);
        await cmd.ExecuteNonQueryAsync();
    }

    private sealed class TestMapDbContextFactory(string connectionString) : IDbContextFactory<HobbiesMapDbContext>
    {
        public HobbiesMapDbContext CreateDbContext() =>
            new(new DbContextOptionsBuilder<HobbiesMapDbContext>()
                .UseNpgsql(connectionString, HobbiesDatabaseOptions.ConfigureMapHistory)
                .Options);
    }

    private sealed class StubActorContext(Guid profileId, bool active = true) : IGalleryActorContext
    {
        public GalleryActor? Current => active
            ? new GalleryActor(profileId, "Hobbies", true)
            : null;
    }

    private sealed class StubSubmissionAuth(Guid profileId) : IMapSubmissionTransactionAuthorization
    {
        public Task<Guid?> ResolveActiveHobbiesOwnerAsync(
            DbConnection connection,
            DbTransaction transaction,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<Guid?>(profileId);
    }
}
