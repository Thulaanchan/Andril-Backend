using System.Data;
using System.Data.Common;
using System.Text.Json;
using Andril.Economy.FlightPoints;
using Andril.Hobbies.Interfaces;
using Andril.Hobbies.Map.Contributions;
using Andril.Hobbies.Map.LocationValidation;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Hobbies;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Xunit;

namespace Andril.IntegrationTests.Database;

public sealed class FlightPointsGrantAtomicityPostgresTests
{
    [LocalPostgresFact]
    public async Task ConcurrentSameContributionAndReplayCreditExactlyOnce()
    {
        await using var fixture = await CreateAsync();
        var owner = Guid.NewGuid();
        var subject = Guid.NewGuid();
        var attraction = Guid.NewGuid();
        var contribution = await SeedAsync(fixture, owner, subject, attraction);
        var gate = new FirstInsertGate();
        var producers = Enumerable.Range(0, 2).Select(_ => Producer(fixture, owner, subject, gate)).ToArray();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var results = await Task.WhenAll(producers.Select(p =>
            p.ClaimApprovedContributionRewardAsync(attraction, contribution, timeout.Token)));

        Assert.Single(results, r => r.Outcome == FlightPointsGrantOutcome.Granted);
        Assert.Single(results, r => r.Outcome == FlightPointsGrantOutcome.AlreadyGranted);
        Assert.Equal(15, results.Sum(r => r.PointsAwarded));
        Assert.All(results, r => Assert.Equal(15L, r.NetBalance));
        var replay = await Producer(fixture, owner, subject).ClaimApprovedContributionRewardAsync(attraction, contribution);
        Assert.Equal(FlightPointsGrantOutcome.AlreadyGranted, replay.Outcome);
        Assert.Equal(0, replay.PointsAwarded);
        Assert.False(replay.IncludesFirstExplorerBonus);
        Assert.Equal(2L, await fixture.ScalarAsync<long>(fixture.OwnerConnection,
            "SELECT count(*) FROM andril_hobbies.flight_point_ledger"));
    }

    [LocalPostgresFact]
    public async Task ConcurrentOwnersReceiveBaseRewardsAndOnlyOneExplorerWithoutForeignLedgerReads()
    {
        await using var fixture = await CreateAsync();
        var attraction = Guid.NewGuid();
        var ownerA = Guid.NewGuid(); var ownerB = Guid.NewGuid();
        var subjectA = Guid.NewGuid(); var subjectB = Guid.NewGuid();
        var contributionA = await SeedAsync(fixture, ownerA, subjectA, attraction);
        var contributionB = await SeedAsync(fixture, ownerB, subjectB, attraction);
        var gate = new FirstInsertGate();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var results = await Task.WhenAll(
            Producer(fixture, ownerA, subjectA, gate).ClaimApprovedContributionRewardAsync(attraction, contributionA, timeout.Token),
            Producer(fixture, ownerB, subjectB, gate).ClaimApprovedContributionRewardAsync(attraction, contributionB, timeout.Token));

        Assert.All(results, r => Assert.Equal(FlightPointsGrantOutcome.Granted, r.Outcome));
        Assert.Equal(new[] { 5, 15 }, results.Select(r => r.PointsAwarded).Order().ToArray());
        Assert.Single(results, r => r.IncludesFirstExplorerBonus);
        Assert.Equal(3L, await fixture.ScalarAsync<long>(fixture.OwnerConnection,
            "SELECT count(*) FROM andril_hobbies.flight_point_ledger"));
        Assert.Equal(1L, await fixture.ScalarAsync<long>(fixture.OwnerConnection,
            "SELECT count(*) FROM andril_hobbies.flight_point_ledger WHERE entry_type=1 AND reward_type=2"));

        await using var scoped = new Factory(fixture, ownerA, subjectA).CreateDbContext();
        await using var tx = await scoped.Database.BeginTransactionAsync();
        Assert.DoesNotContain(await scoped.FlightPointsLedgerEntries.AsNoTracking().ToArrayAsync(),
            row => row.OwnerHobbiesModuleProfileId == ownerB);
        Assert.True(await scoped.Database.SqlQueryRaw<bool>(
            "SELECT NOT rolsuper AND NOT rolbypassrls AS \"Value\" FROM pg_roles WHERE rolname=current_user").SingleAsync());
    }

    [LocalPostgresFact]
    public async Task ForeignClaimAndRevokedAuthorityCannotCommitEitherRewardComponent()
    {
        await using var fixture = await CreateAsync();
        var owner = Guid.NewGuid(); var subject = Guid.NewGuid(); var attraction = Guid.NewGuid();
        var contribution = await SeedAsync(fixture, owner, subject, attraction);

        var foreign = await Producer(fixture, Guid.NewGuid(), Guid.NewGuid())
            .ClaimApprovedContributionRewardAsync(attraction, contribution);
        Assert.Equal(FlightPointsGrantOutcome.Ineligible, foreign.Outcome);

        var authority = new Authority(owner, revokeBeforeCommit: true);
        var revoked = await new FlightPointsRewardProducerService(
            new Factory(fixture, owner, subject), authority, new Actor(owner))
            .ClaimApprovedContributionRewardAsync(attraction, contribution);
        Assert.Equal(FlightPointsGrantOutcome.Denied, revoked.Outcome);
        Assert.Equal(0L, await fixture.ScalarAsync<long>(fixture.OwnerConnection,
            "SELECT count(*) FROM andril_hobbies.flight_point_ledger"));

        var allowed = await Producer(fixture, owner, subject).ClaimApprovedContributionRewardAsync(attraction, contribution);
        Assert.Equal(15, allowed.PointsAwarded);
    }

    [LocalPostgresFact]
    public async Task UpgradeRefusesLegacyDuplicateGrantsWithoutRewritingTheLedger()
    {
        await using var fixture = await WorkstreamBRestrictedRolePostgresTests.RestrictedFixture.CreateAsync();
        await using var db = fixture.OpenMap(fixture.OwnerConnection);
        await db.Database.MigrateAsync("20261202010100_HardenHobbiesMapAndFlightPointsSecurity");
        var owner = Guid.NewGuid(); var contribution = Guid.NewGuid(); var attraction = Guid.NewGuid();
        await fixture.ExecOwnerAsync($"""
            INSERT INTO andril_hobbies.flight_point_ledger
                (ledger_entry_id, owner_hobbies_module_profile_id, contribution_id, attraction_id,
                 entry_type, reward_type, points_delta, idempotency_key, created_at_utc)
            VALUES ('{Guid.NewGuid()}', '{owner}', '{contribution}', '{attraction}', 1, 1, 5, 'legacy-a', now()),
                   ('{Guid.NewGuid()}', '{owner}', '{contribution}', '{attraction}', 1, 1, 5, 'legacy-b', now());
            """);

        var error = await Assert.ThrowsAsync<PostgresException>(() => db.Database.MigrateAsync());
        Assert.Equal(PostgresErrorCodes.UniqueViolation, error.SqlState);
        Assert.Equal(2, await db.FlightPointsLedgerEntries.CountAsync());
        Assert.DoesNotContain("20261203030000_FlightPointsGrantUniqueness", await db.Database.GetAppliedMigrationsAsync());
    }

    private static FlightPointsRewardProducerService Producer(
        WorkstreamBRestrictedRolePostgresTests.RestrictedFixture fixture,
        Guid owner, Guid subject, DbCommandInterceptor? commands = null) =>
        new(new Factory(fixture, owner, subject, commands), new Authority(owner), new Actor(owner));

    private static async Task<WorkstreamBRestrictedRolePostgresTests.RestrictedFixture> CreateAsync()
    {
        var fixture = await WorkstreamBRestrictedRolePostgresTests.RestrictedFixture.CreateAsync();
        try
        {
            await using var db = fixture.OpenMap(fixture.OwnerConnection);
            await db.Database.MigrateAsync();
            await fixture.ExecOwnerAsync($"""
                GRANT USAGE ON SCHEMA andril_hobbies TO "{fixture.RuntimeRole}";
                GRANT SELECT ON andril_hobbies.map_contributions, andril_hobbies.map_moderation_receipts,
                    andril_hobbies.map_moderation_audit, andril_hobbies.map_private_media TO "{fixture.RuntimeRole}";
                GRANT SELECT, INSERT ON andril_hobbies.flight_point_ledger TO "{fixture.RuntimeRole}";
                """);
            return fixture;
        }
        catch
        {
            await fixture.DisposeAsync();
            throw;
        }
    }

    private static async Task<Guid> SeedAsync(
        WorkstreamBRestrictedRolePostgresTests.RestrictedFixture fixture,
        Guid owner, Guid subject, Guid attraction)
    {
        var contribution = Guid.NewGuid(); var session = Guid.NewGuid();
        var media = Guid.NewGuid(); var decision = Guid.NewGuid(); var now = DateTimeOffset.UtcNow;
        var evidence = JsonSerializer.Serialize(new MapContributionLocationEvidence(6.9271, 79.8612, 6.9271, 79.8612, 5.0, now, now));
        await fixture.ExecOwnerAsync($"""
            INSERT INTO andril_hobbies.map_attractions (attraction_id, name, latitude, longitude)
            VALUES ('{attraction}', 'Synthetic attraction', 6.9271, 79.8612) ON CONFLICT DO NOTHING;
            INSERT INTO andril_hobbies.map_contribution_capture_sessions
                (session_id, owner_hobbies_module_profile_id, attraction_id, started_at_utc, completed_at_utc)
            VALUES ('{session}', '{owner}', '{attraction}', '{now.AddMinutes(-2):O}', '{now.AddMinutes(-1):O}');
            INSERT INTO andril_hobbies.map_contributions
                (contribution_id, owner_hobbies_module_profile_id, attraction_id, capture_session_id,
                 private_photo_storage_object_key, description, location_evidence, submitted_at_utc, moderation_status)
            VALUES ('{contribution}', '{owner}', '{attraction}', '{session}', 'map/{media}.jpg',
                'Synthetic approved evidence', '{evidence}'::jsonb, '{now:O}', 1);
            INSERT INTO andril_hobbies.map_private_media
                (media_id, subject_id, profile_id, attraction_id, session_id, capture_challenge, reserved_at,
                 upload_expires_at, private_reference, version, sha256, captured_at, finalized_at)
            VALUES ('{media}', '{subject}', '{owner}', '{attraction}', '{session}', '{Guid.NewGuid()}',
                '{now.AddSeconds(-30):O}', '{now.AddSeconds(60):O}', 'map/{media}.jpg', 'v1',
                '{new string('A', 64)}', '{now.AddSeconds(-5):O}', '{now:O}');
            INSERT INTO andril_hobbies.map_moderation_receipts
                (decision_id, contribution_id, attraction_id, profile_id, session_id, reviewer_subject,
                 action, expected_revision, revision, decided_at, media_id)
            VALUES ('{decision}', '{contribution}', '{attraction}', '{owner}', '{session}', '{Guid.NewGuid()}',
                1, 0, 1, '{now:O}', '{media}');
            INSERT INTO andril_hobbies.map_moderation_audit (decision_id) VALUES ('{decision}');
            """);
        return contribution;
    }

    private sealed class Actor(Guid profile) : IGalleryActorContext
    {
        public GalleryActor? Current => new(profile, "Hobbies", true);
    }

    private sealed class Authority(Guid profile, bool revokeBeforeCommit = false) : IMapSubmissionTransactionAuthorization
    {
        private int _calls;
        public Task<Guid?> ResolveActiveHobbiesOwnerAsync(DbConnection connection, DbTransaction transaction,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<Guid?>(revokeBeforeCommit && Interlocked.Increment(ref _calls) > 1 ? null : profile);
    }

    private sealed class Factory(WorkstreamBRestrictedRolePostgresTests.RestrictedFixture fixture,
        Guid profile, Guid subject, DbCommandInterceptor? commands = null) : IDbContextFactory<HobbiesMapDbContext>
    {
        public HobbiesMapDbContext CreateDbContext()
        {
            var settings = new NpgsqlConnectionStringBuilder(fixture.RuntimeConnection) { Enlist = false };
            var options = new DbContextOptionsBuilder<HobbiesMapDbContext>().UseNpgsql(settings.ConnectionString)
                .AddInterceptors(new BindOwner(profile, subject));
            if (commands is not null) options.AddInterceptors(commands);
            return new(options.Options);
        }

        public Task<HobbiesMapDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(CreateDbContext());
    }

    private sealed class BindOwner(Guid profile, Guid subject) : DbTransactionInterceptor
    {
        public override async ValueTask<DbTransaction> TransactionStartedAsync(DbConnection connection,
            TransactionEndEventData eventData, DbTransaction result, CancellationToken cancellationToken = default)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = result;
            command.CommandText = "SELECT set_config('andril.hobbies_profile', @profile, true), set_config('andril.subject', @subject, true)";
            command.Parameters.Add(new NpgsqlParameter("profile", profile.ToString()));
            command.Parameters.Add(new NpgsqlParameter("subject", subject.ToString()));
            await command.ExecuteNonQueryAsync(cancellationToken);
            return result;
        }
    }

    private sealed class FirstInsertGate : DbCommandInterceptor
    {
        private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _arrivals;

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("INSERT INTO andril_hobbies.flight_point_ledger", StringComparison.Ordinal)
                && Interlocked.Increment(ref _arrivals) <= 2)
            {
                if (Volatile.Read(ref _arrivals) == 2) _ready.TrySetResult();
                await _ready.Task.WaitAsync(cancellationToken);
            }
            return result;
        }
    }
}
