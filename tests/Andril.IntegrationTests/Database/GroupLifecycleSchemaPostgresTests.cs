#nullable enable
using Andril.Common.Accounts.Profiles;
using Andril.Groups.Interfaces;
using Andril.Groups.Lifecycle;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Groups;
using Andril.Groups.Entities;
using Andril.Groups.Policies;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Xunit;

namespace Andril.IntegrationTests.Database;

public sealed class GroupLifecycleSchemaPostgresTests
{
    [LocalPostgresFact]
    public async Task AdditiveMigrationPreservesExistingGroupsMembershipsAndLegacyInactiveState()
    {
        await using var fixture = await SharedGroupsDatabase.CreateAsync();
        var owner = await fixture.SeedAsync("hobbies");
        var group = await fixture.CreateGroupAsync(owner, new("hobbies", GroupKind.Club), new("Existing", null, false));
        await using var db = fixture.Open();
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("20261128103000_LearningGroupEligibility");
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE andril_groups.groups SET is_active=false WHERE id={group.Id}");
        await migrator.MigrateAsync();
        Assert.False(db.Database.HasPendingModelChanges());
        var row = await db.Database.SqlQuery<Shape>($"""
            SELECT is_active AS "Active", revision AS "Revision", archived_at_utc AS "Archived",
                recovery_expires_at_utc AS "Expires", deleted_at_utc AS "Deleted"
            FROM andril_groups.groups WHERE id={group.Id} AND module='hobbies'
            """).SingleAsync();
        Assert.False(row.Active);
        Assert.Equal(group.Revision, row.Revision);
        Assert.Null(row.Archived);
        Assert.Null(row.Expires);
        Assert.Null(row.Deleted);
        Assert.Equal(1, await fixture.CountAsync("memberships"));
        Assert.Equal(0, await db.Database.SqlQuery<int>($"SELECT count(*)::integer AS \"Value\" FROM andril_groups.lifecycle_receipts").SingleAsync());

        // Mandatory identity retained; independent disposable scenario fixtures.
        await ScopedCountsAndUnavailableEvidenceKeepTheConfirmedThreshold();
        await ConcurrentArchivalAndReplayKeepOneReceiptAndOriginalDeadline();
        await MessageCommitBeforeTheArchivalFenceIsMeasuredAndPreventsArchival();
        await ArchivalFencePreventsLaterFixtureMessagePublicationToArchivedGroup();
        await RevocationAfterAuditWriteRollsBackGroupAndReceipt();
        await AuditInsertFailureRollsBackTheStateWrite();
        await MissingFenceForeignAuthorityAndCancellationCannotMutate();
        await ScopedDefinerCountsAllRetainedMembersDespiteCallerRls();
        await ForeignScopeAndInactiveOwnerCannotReadFacts();
        await SqlOnlyMigrationRoundTripPreservesTheModelAndGroup();
        await FixtureRollingWindowEndpointsAreMeasuredWithoutTreatingMissingAsZero();
        await ExistingRuntimeReadsConfigurationAndAdmissionDenyArchivedGroups();
    }

    [LocalPostgresFact]
    public async Task LifecycleStorageDeniesOrdinaryRuntimeAndProtectsRecoveryAuditAndDowngrade()
    {
        await using var fixture = await SharedGroupsDatabase.CreateAsync();
        var owner = await fixture.SeedAsync("hobbies");
        var group = await fixture.CreateGroupAsync(owner, new("hobbies", GroupKind.Club), new("Existing", null, false));
        await using var db = fixture.Open();
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT set_config('role',{fixture.Role},true)");
            var denied = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlRawAsync("SELECT * FROM andril_groups.lifecycle_receipts"));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
            await tx.RollbackAsync();
        }
        // Explicit fixture-owner transition: no production authority or migration-time archival.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH archived AS (
                UPDATE andril_groups.groups SET is_active=false, revision=revision+1,
                    archived_at_utc=statement_timestamp(), recovery_expires_at_utc=statement_timestamp()+interval '720 hours'
                WHERE id={group.Id} AND module='hobbies' RETURNING *
            ) INSERT INTO andril_groups.lifecycle_receipts
                (group_id,module,request_id,operation,state,expected_revision,revision,evidence_id,recorded_at_utc,archived_at_utc,recovery_expires_at_utc)
              SELECT id,module,gen_random_uuid(),1,2,revision-1,revision,gen_random_uuid(),statement_timestamp(),archived_at_utc,recovery_expires_at_utc FROM archived
            """);
        Assert.Equal(PostgresErrorCodes.CheckViolation, (await Assert.ThrowsAsync<PostgresException>(() =>
            db.Database.ExecuteSqlInterpolatedAsync($"UPDATE andril_groups.groups SET archived_at_utc=archived_at_utc+interval '1 second', recovery_expires_at_utc=recovery_expires_at_utc+interval '1 second', revision=revision+1 WHERE id={group.Id}"))).SqlState);
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, (await Assert.ThrowsAsync<PostgresException>(() =>
            db.Database.ExecuteSqlRawAsync("DELETE FROM andril_groups.lifecycle_receipts"))).SqlState);
        await Assert.ThrowsAsync<PostgresException>(() => db.GetService<IMigrator>().MigrateAsync("20261128103000_LearningGroupEligibility"));
        Assert.Equal(1, await fixture.CountAsync("memberships"));
        Assert.Equal(1, await db.Database.SqlQuery<int>($"SELECT count(*)::integer AS \"Value\" FROM andril_groups.lifecycle_receipts").SingleAsync());

        // Synthetic external authorities prove transactions, never runtime integration.
        await RestoreRetainsFiftyMembersClearsArchiveAndReplaysExactlyOnceWithoutM4();
        await ConcurrentRestorationHasOneWinnerAndOneReceipt();
        await CurrentFreeQuotaBlocksRestoreWithoutDeletingAnything();
        await PremiumRestoresBeyondFreeQuotaAtOneHundredMembers();
        await DowngradedOverCapacityRestorationRemainsDormantAndRetainsMembers();
        await ExpiredForeignDeniedMissingAuthorityAndWrongScopeCannotRestore();
        await FreshAuthorityRevocationRollsBackRestoreAndReceipt();
        await RecoveryDeadlineIsCheckedAfterWaitingForGroupFence();
        await ExpiryAssessmentIsReadOnlyAndRequiresAcceptedClearedHolds();
        await HeldMissingAndCounterfeitCleanupCannotMarkTerminal();
        await VerifiedTerminalMetadataReplaysWithoutPhysicalErasureOrSecondReceipt();
        await ConcurrentTerminalAttemptsProduceOneImmutableReceipt();
        await HoldVerificationFailureAfterAuditRollsBackTerminalWrite();
        await RestoreAndTerminalCompletionSerializeAcrossTheSameGroupFence();
        await CleanupReceiptIsBoundToGroupModuleAndRevision();
    }

    private sealed record Shape(bool Active, long Revision, DateTimeOffset? Archived, DateTimeOffset? Expires, DateTimeOffset? Deleted);

    // Shared fixture-only authorities. No production registrations or live owner grants.
    private static async Task ScopedCountsAndUnavailableEvidenceKeepTheConfirmedThreshold()
    {
        await using var f = await SharedGroupsDatabase.CreateAsync();
        var actor = await f.SeedAsync("hobbies");
        await Init(f);
        foreach (var (count, expected) in new[] {
            (0L, GroupLifecycleOutcome.Applied), (9L, GroupLifecycleOutcome.Applied),
            (10L, GroupLifecycleOutcome.NotEligible), (11L, GroupLifecycleOutcome.NotEligible),
            (-1L, GroupLifecycleOutcome.Unavailable) })
        {
            var group = await Group(f, actor);
            await Activity(f, group, count);
            var result = await Repo(f, actor).ArchiveAsync(group, Guid.NewGuid(), 1);
            Assert.Equal(expected, result.Outcome);
            var row = await Read(f, group);
            Assert.Equal(expected != GroupLifecycleOutcome.Applied, row.Active);
            if (result.Next is { } next)
            {
                Assert.Equal(TimeSpan.FromDays(30), next.RecoveryExpiresAtUtc - next.ArchivedAtUtc);
                Assert.Equal(TimeSpan.Zero, next.ArchivedAtUtc!.Value.Offset);
            }
        }
        var unavailable = await Group(f, actor);
        Assert.Equal(GroupLifecycleOutcome.Unavailable, (await Repo(f, actor).ArchiveAsync(unavailable, Guid.NewGuid(), 1)).Outcome);
        Assert.True((await Read(f, unavailable)).Active);
    }
    private static async Task ConcurrentArchivalAndReplayKeepOneReceiptAndOriginalDeadline()
    {
        await using var f = await SharedGroupsDatabase.CreateAsync();
        var actor = await f.SeedAsync("hobbies");
        await Init(f);
        var group = await Group(f, actor);
        await Activity(f, group, 0);
        var keys = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var results = await Task.WhenAll(keys.Select(key => Repo(f, actor).ArchiveAsync(group, key, 1)));
        Assert.Single(results, r => r.Outcome == GroupLifecycleOutcome.Applied);
        Assert.Single(results, r => r.Outcome == GroupLifecycleOutcome.Conflict);
        var first = results.Single(r => r.Next is not null).Next!;
        var key = keys[Array.FindIndex(results, r => r.Outcome == GroupLifecycleOutcome.Applied)];
        var replay = await Repo(f, actor).ArchiveAsync(group, key, 1);
        Assert.Equal(GroupLifecycleOutcome.AlreadyApplied, replay.Outcome);
        Assert.Equal(first, replay.Next);
        Assert.Equal(1, await Receipts(f));
        Assert.Equal(GroupLifecycleOutcome.Conflict, (await Repo(f, actor).ArchiveAsync(group, key, 2)).Outcome);
        Assert.Equal(GroupLifecycleOutcome.Denied, (await new PostgresGroupLifecycleRepository(f.Options(),
            new Authority(actor) { Denied = true }, new Messages()).ArchiveAsync(group, key, 1)).Outcome);
        Assert.Equal(1, await Receipts(f));
    }
    private static async Task MessageCommitBeforeTheArchivalFenceIsMeasuredAndPreventsArchival()
    {
        await using var f = await SharedGroupsDatabase.CreateAsync();
        var actor = await f.SeedAsync("hobbies");
        await Init(f);
        var group = await Group(f, actor);
        await Activity(f, group, 9);
        await using var writer = f.Open();
        await using var tx = await writer.Database.BeginTransactionAsync();
        await writer.Database.ExecuteSqlRawAsync("SELECT andril_groups.lock_group_operations()");
        var archive = Repo(f, actor).ArchiveAsync(group, Guid.NewGuid(), 1);
        await Task.Delay(100);
        Assert.False(archive.IsCompleted);
        await writer.Database.ExecuteSqlInterpolatedAsync($"UPDATE andril_groups.fixture_message_activity SET message_count=10,revision=gen_random_uuid(),recorded_at_utc=clock_timestamp() WHERE group_id={group.GroupId}");
        await tx.CommitAsync();
        Assert.Equal(GroupLifecycleOutcome.NotEligible, (await archive).Outcome);
        Assert.True((await Read(f, group)).Active);
        Assert.Equal(0, await Receipts(f));
    }
    private static async Task ArchivalFencePreventsLaterFixtureMessagePublicationToArchivedGroup()
    {
        await using var f = await SharedGroupsDatabase.CreateAsync();
        var actor = await f.SeedAsync("hobbies");
        await Init(f);
        var group = await Group(f, actor);
        await Activity(f, group, 9);
        var source = new Messages { Hold = true };
        var archive = new PostgresGroupLifecycleRepository(f.Options(), new Authority(actor), source)
            .ArchiveAsync(group, Guid.NewGuid(), 1);
        await source.Entered.Task.WaitAsync(TimeSpan.FromSeconds(20));
        var message = PublishFixtureMessage(f, group);
        await Task.Delay(100);
        Assert.False(message.IsCompleted);
        source.Release.TrySetResult(true);
        Assert.Equal(GroupLifecycleOutcome.Applied, (await archive).Outcome);
        Assert.False(await message);
        await using var db = f.Open();
        Assert.Equal(9, await db.Database.SqlQuery<long>($"SELECT message_count AS \"Value\" FROM andril_groups.fixture_message_activity WHERE group_id={group.GroupId}").SingleAsync());
        Assert.Equal(1, await f.CountAsync("memberships"));
    }
    private static async Task RevocationAfterAuditWriteRollsBackGroupAndReceipt()
    {
        await using var f = await SharedGroupsDatabase.CreateAsync();
        var actor = await f.SeedAsync("hobbies");
        await Init(f);
        var group = await Group(f, actor);
        await Activity(f, group, 0);
        var repo = new PostgresGroupLifecycleRepository(f.Options(), new Authority(actor) { FailFinal = true }, new Messages());
        Assert.Equal(GroupLifecycleOutcome.Conflict, (await repo.ArchiveAsync(group, Guid.NewGuid(), 1)).Outcome);
        var row = await Read(f, group);
        Assert.True(row.Active);
        Assert.Equal(1, row.Revision);
        Assert.Null(row.Archived);
        Assert.Equal(0, await Receipts(f));
    }
    private static async Task AuditInsertFailureRollsBackTheStateWrite()
    {
        await using var f = await SharedGroupsDatabase.CreateAsync();
        var actor = await f.SeedAsync("hobbies");
        await Init(f);
        var group = await Group(f, actor);
        await Activity(f, group, 0);
        await using (var db = f.Open()) await db.Database.ExecuteSqlRawAsync("""
            CREATE FUNCTION andril_groups.fixture_reject_receipt() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN RAISE EXCEPTION 'fixture receipt rejected' USING ERRCODE='23514'; END $$;
            CREATE TRIGGER fixture_reject_receipt BEFORE INSERT ON andril_groups.lifecycle_receipts
                FOR EACH ROW EXECUTE FUNCTION andril_groups.fixture_reject_receipt();
            """);
        var error = await Assert.ThrowsAsync<DbUpdateException>(() => Repo(f, actor).ArchiveAsync(group, Guid.NewGuid(), 1));
        Assert.Equal(PostgresErrorCodes.CheckViolation, Assert.IsType<PostgresException>(error.InnerException).SqlState);
        Assert.True((await Read(f, group)).Active);
        Assert.Equal(0, await Receipts(f));
    }
    private static async Task MissingFenceForeignAuthorityAndCancellationCannotMutate()
    {
        await using var f = await SharedGroupsDatabase.CreateAsync();
        var actor = await f.SeedAsync("hobbies");
        var other = await f.SeedAsync("hobbies");
        await Init(f);
        var group = await Group(f, actor);
        await Activity(f, group, 0);
        var missing = new PostgresGroupLifecycleRepository(f.Options(), new Authority(actor), new UnavailableGroupMessageActivityAuthority());
        Assert.Equal(GroupLifecycleOutcome.Unavailable, (await missing.ArchiveAsync(group, Guid.NewGuid(), 1)).Outcome);
        Assert.Equal(GroupLifecycleOutcome.Denied, (await Repo(f, other).ArchiveAsync(group, Guid.NewGuid(), 1)).Outcome);
        Assert.Equal(GroupLifecycleOutcome.Unavailable, (await Repo(f, actor).ArchiveAsync(new(group.GroupId, new("social", GroupKind.Zone)), Guid.NewGuid(), 1)).Outcome);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Repo(f, actor).ArchiveAsync(group, Guid.NewGuid(), 1, cancelled.Token));
        await using (var connection = new NpgsqlConnection(f.Database.ConnectionString))
        {
            await connection.OpenAsync();
            await using (var command = new NpgsqlCommand("SELECT set_config('role',@role,false)", connection))
            { command.Parameters.AddWithValue("role", f.Role); await command.ExecuteNonQueryAsync(); }
            var restricted = new PostgresGroupLifecycleRepository(new DbContextOptionsBuilder<GroupsDbContext>().UseNpgsql(connection).Options,
                new Authority(actor), new Messages());
            var denied = await Assert.ThrowsAsync<PostgresException>(() => restricted.ArchiveAsync(group, Guid.NewGuid(), 1));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
        }
        Assert.True((await Read(f, group)).Active);
        Assert.Equal(0, await Receipts(f));
    }

    internal static async Task Init(SharedGroupsDatabase f)
    {
        await using var db = f.Open();
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE andril_groups.fixture_message_activity(group_id uuid,module text,message_count bigint,revision uuid,
                recorded_at_utc timestamptz NOT NULL DEFAULT clock_timestamp(),
                PRIMARY KEY(group_id,module));
            """);
    }
    internal static async Task<GroupLifecycleScope> Group(SharedGroupsDatabase f, SharedGroupsDatabase.Actor actor)
    {
        var scope = new GroupModuleScope("hobbies", GroupKind.Club);
        return new((await f.CreateGroupAsync(actor, scope, new("Fixture", null, false))).Id, scope);
    }
    internal static async Task Activity(SharedGroupsDatabase f, GroupLifecycleScope group, long count)
    {
        await using var db = f.Open();
        await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO andril_groups.fixture_message_activity(group_id,module,message_count,revision) VALUES ({group.GroupId},{group.Scope.Module},{count},{Guid.NewGuid()})");
    }
    internal static PostgresGroupLifecycleRepository Repo(SharedGroupsDatabase f, SharedGroupsDatabase.Actor actor) =>
        new(f.Options(), new Authority(actor), new Messages());
    internal static async Task<Row> Read(SharedGroupsDatabase f, GroupLifecycleScope group)
    {
        await using var db = f.Open();
        return await db.Database.SqlQuery<Row>($"SELECT is_active AS \"Active\",revision AS \"Revision\",archived_at_utc AS \"Archived\" FROM andril_groups.groups WHERE id={group.GroupId}").SingleAsync();
    }
    internal static async Task<int> Receipts(SharedGroupsDatabase f)
    {
        await using var db = f.Open();
        return await db.Database.SqlQuery<int>($"SELECT count(*)::integer AS \"Value\" FROM andril_groups.lifecycle_receipts").SingleAsync();
    }
    private static async Task<bool> PublishFixtureMessage(SharedGroupsDatabase f, GroupLifecycleScope group)
    {
        await using var db = f.Open();
        await using var tx = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlRawAsync("SELECT andril_groups.lock_group_operations()");
        var active = await db.Database.SqlQuery<bool>($"SELECT is_active AS \"Value\" FROM andril_groups.groups WHERE id={group.GroupId}").SingleAsync();
        if (!active) return false;
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE andril_groups.fixture_message_activity SET message_count=message_count+1,revision=gen_random_uuid(),recorded_at_utc=clock_timestamp() WHERE group_id={group.GroupId}");
        await tx.CommitAsync();
        return true;
    }
    internal sealed record Row(bool Active, long Revision, DateTimeOffset? Archived);
    internal sealed class Authority(SharedGroupsDatabase.Actor actor) : IGroupLifecycleTransactionAuthority
    {
        private readonly Guid version = Guid.NewGuid();
        private int checks;
        internal bool Denied { get; init; }
        internal bool FailFinal { get; init; }
        public async Task<bool> PrepareAsync(GroupsDbContext db, GroupLifecycleScope group, GroupLifecycleOperation operation, CancellationToken token)
        {
            if (group.Scope.Module != "hobbies") return false;
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT set_config('andril.account',{actor.Account.ToString()},true),set_config('andril.subject',{actor.Subject.ToString()},true),set_config('andril.module','hobbies',true)", token);
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT id FROM andril_identity.accounts WHERE id={actor.Account} FOR NO KEY UPDATE", token);
            return true;
        }
        public async Task<GroupLifecycleAuthorization?> ReadAsync(GroupsDbContext db, GroupLifecycleSnapshot current, GroupLifecycleOperation op, CancellationToken token)
        {
            var owned = await db.Database.SqlQuery<bool>($"SELECT EXISTS (SELECT FROM andril_groups.groups WHERE id={current.Group.GroupId} AND module={current.Group.Scope.Module} AND creator_profile_id={actor.Profile}) AND andril_groups.actor_standing({actor.Profile},{current.Group.Scope.Module}) AS \"Value\"").SingleAsync(token);
            return new(current.Group, op, current.Revision, version,
                owned && !Denied ? GroupLifecycleAuthorityStatus.Granted : GroupLifecycleAuthorityStatus.Denied);
        }
        public Task<bool> IsCurrentAsync(GroupsDbContext db, GroupLifecycleSnapshot admitted, GroupLifecycleAuthorization evidence, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult(evidence.EvidenceId == version && (!FailFinal || Interlocked.Increment(ref checks) < 2));
        }
    }
    internal sealed class Messages : IGroupMessageActivityAuthority, IGroupArchivalActivityFence
    {
        internal bool Hold { get; init; }
        internal TaskCompletionSource<bool> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<bool> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Guid rules = Guid.NewGuid();
        public async Task<bool> AcquireForArchivalAsync(GroupsDbContext db, GroupLifecycleScope group, CancellationToken token)
        {
            await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(hashtextextended('m5.activity.fixture',0))", token);
            Entered.TrySetResult(true);
            if (Hold) await Release.Task.WaitAsync(token);
            return true;
        }
        public async Task<GroupMessageActivity?> ReadAsync(GroupsDbContext db, GroupLifecycleScope group, DateTimeOffset start, DateTimeOffset end, CancellationToken token)
        {
            // Fixture-only qualification: synthetic batch messages share this server
            // timestamp. These endpoint semantics do not approve production M4 rules.
            var row = await db.Database.SqlQuery<Facts>($"SELECT CASE WHEN recorded_at_utc >= {start} AND recorded_at_utc <= {end} THEN message_count ELSE 0 END AS \"Count\",revision AS \"Revision\" FROM andril_groups.fixture_message_activity WHERE group_id={group.GroupId} AND module={group.Scope.Module}").SingleOrDefaultAsync(token);
            return row is null ? null : new(group, start, end, row.Count, Guid.NewGuid(), row.Revision, rules, true);
        }
        public Task<bool> IsCurrentAsync(GroupsDbContext db, GroupMessageActivity evidence, CancellationToken token) =>
            db.Database.SqlQuery<bool>($"SELECT EXISTS (SELECT FROM andril_groups.fixture_message_activity WHERE group_id={evidence.Group.GroupId} AND module={evidence.Group.Scope.Module} AND revision={evidence.SourceRevision}) AS \"Value\"").SingleAsync(token);
        private sealed record Facts(long Count, Guid Revision);
    }

    private static PostgresGroupLifecycleRepository RestoreRepo(SharedGroupsDatabase f,
        SharedGroupsDatabase.Actor actor, bool failFinal = false) => new(f.Options(),
            new Authority(actor) { FailFinal = failFinal }, new UnavailableGroupMessageActivityAuthority());

    internal static async Task<GroupLifecycleScope> Archived(SharedGroupsDatabase f,
        SharedGroupsDatabase.Actor actor, int ageDays = 1)
    {
        var group = await Group(f, actor);
        await using var db = f.Open();
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE andril_groups.groups SET is_active=false,revision=2,archived_at_utc=statement_timestamp()-make_interval(days => {ageDays}),recovery_expires_at_utc=statement_timestamp()-make_interval(days => {ageDays})+interval '720 hours' WHERE id={group.GroupId}");
        return group;
    }
    private static async Task RestoreRetainsFiftyMembersClearsArchiveAndReplaysExactlyOnceWithoutM4()
    {
        await using var f = await SharedGroupsDatabase.CreateAsync();
        var actor = await f.SeedAsync("hobbies");
        var group = await Archived(f, actor);
        await f.SeedExistingClubMembersAsync(group.GroupId, 49);
        var key = Guid.NewGuid();
        var repo = RestoreRepo(f, actor);
        var applied = await repo.RestoreAsync(group, key, 2);
        Assert.Equal(GroupLifecycleOutcome.Applied, applied.Outcome);
        Assert.Equal(GroupLifecycleState.Active, applied.Next!.State);
        Assert.Equal(3, applied.Next.Revision);
        Assert.Null(applied.Next.ArchivedAtUtc);
        Assert.Null(applied.Next.RecoveryExpiresAtUtc);
        Assert.Equal(50, await f.CountAsync("memberships"));
        var replay = await repo.RestoreAsync(group, key, 2);
        Assert.Equal(GroupLifecycleOutcome.AlreadyApplied, replay.Outcome);
        Assert.Equal(applied.Next, replay.Next);
        Assert.Equal(1, await Receipts(f));
        Assert.Equal(GroupLifecycleOutcome.Conflict, (await repo.RestoreAsync(group, key, 3)).Outcome);
    }
    private static async Task ConcurrentRestorationHasOneWinnerAndOneReceipt()
    {
        await using var f = await SharedGroupsDatabase.CreateAsync();
        var actor = await f.SeedAsync("hobbies");
        var group = await Archived(f, actor);
        var results = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => RestoreRepo(f, actor).RestoreAsync(group, Guid.NewGuid(), 2)));
        Assert.Single(results, r => r.Outcome == GroupLifecycleOutcome.Applied);
        Assert.Single(results, r => r.Outcome == GroupLifecycleOutcome.Conflict);
        Assert.Equal(1, await Receipts(f));
    }
    private static async Task CurrentFreeQuotaBlocksRestoreWithoutDeletingAnything()
    {
        await using var f = await SharedGroupsDatabase.CreateAsync();
        var actor = await f.SeedAsync("hobbies");
        var group = await Archived(f, actor);
        for (var i = 0; i < 5; i++) await Group(f, actor);
        Assert.Equal(GroupLifecycleOutcome.NotEligible, (await RestoreRepo(f, actor).RestoreAsync(group, Guid.NewGuid(), 2)).Outcome);
        Assert.False((await Read(f, group)).Active);
        Assert.Equal(6, await f.CountAsync("groups"));
        Assert.Equal(6, await f.CountAsync("memberships"));
        Assert.Equal(0, await Receipts(f));
    }
    private static async Task PremiumRestoresBeyondFreeQuotaAtOneHundredMembers()
    {
        await using var f = await SharedGroupsDatabase.CreateAsync();
        var actor = await f.SeedAsync("hobbies");
        await f.SetPremiumAsync(actor, DateTimeOffset.UtcNow.AddDays(1));
        var group = await Archived(f, actor);
        for (var i = 0; i < 6; i++) await Group(f, actor);
        await f.SeedExistingClubMembersAsync(group.GroupId, 99);
        Assert.Equal(GroupLifecycleOutcome.Applied, (await RestoreRepo(f, actor).RestoreAsync(group, Guid.NewGuid(), 2)).Outcome);
        Assert.Equal(106, await f.CountAsync("memberships"));
    }
    private static async Task DowngradedOverCapacityRestorationRemainsDormantAndRetainsMembers()
    {
        await using var f = await SharedGroupsDatabase.CreateAsync();
        var actor = await f.SeedAsync("hobbies");
        await f.SetPremiumAsync(actor, DateTimeOffset.UtcNow.AddDays(1));
        var group = await Archived(f, actor);
        await f.SeedExistingClubMembersAsync(group.GroupId, 50);
        await f.SetPremiumAsync(actor, DateTimeOffset.UtcNow.AddDays(-1));
        Assert.Equal(GroupLifecycleOutcome.Unavailable, (await RestoreRepo(f, actor).RestoreAsync(group, Guid.NewGuid(), 2)).Outcome);
        Assert.False((await Read(f, group)).Active);
        Assert.Equal(51, await f.CountAsync("memberships"));
        Assert.Equal(0, await Receipts(f));
    }
    private static async Task ExpiredForeignDeniedMissingAuthorityAndWrongScopeCannotRestore()
    {
        await using var f = await SharedGroupsDatabase.CreateAsync();
        var actor = await f.SeedAsync("hobbies");
        var other = await f.SeedAsync("hobbies");
        var group = await Archived(f, actor, 31);
        Assert.Equal(GroupLifecycleOutcome.Expired, (await RestoreRepo(f, actor).RestoreAsync(group, Guid.NewGuid(), 2)).Outcome);
        Assert.Equal(GroupLifecycleOutcome.Denied, (await RestoreRepo(f, other).RestoreAsync(group, Guid.NewGuid(), 2)).Outcome);
        var missing = new PostgresGroupLifecycleRepository(f.Options(), new UnavailableGroupLifecycleTransactionAuthority(), new UnavailableGroupMessageActivityAuthority());
        Assert.Equal(GroupLifecycleOutcome.Unavailable, (await missing.RestoreAsync(group, Guid.NewGuid(), 2)).Outcome);
        Assert.Equal(GroupLifecycleOutcome.Unavailable, (await RestoreRepo(f, actor).RestoreAsync(new(group.GroupId, new("social", GroupKind.Zone)), Guid.NewGuid(), 2)).Outcome);
        Assert.False((await Read(f, group)).Active);
        Assert.Equal(0, await Receipts(f));
    }
    private static async Task FreshAuthorityRevocationRollsBackRestoreAndReceipt()
    {
        await using var f = await SharedGroupsDatabase.CreateAsync();
        var actor = await f.SeedAsync("hobbies");
        var group = await Archived(f, actor);
        var before = await Read(f, group);
        Assert.Equal(GroupLifecycleOutcome.Conflict, (await RestoreRepo(f, actor, true).RestoreAsync(group, Guid.NewGuid(), 2)).Outcome);
        Assert.Equal(before, await Read(f, group));
        Assert.Equal(0, await Receipts(f));
        Assert.Equal(1, await f.CountAsync("memberships"));
    }
    private static async Task RecoveryDeadlineIsCheckedAfterWaitingForGroupFence()
    {
        await using var f = await SharedGroupsDatabase.CreateAsync();
        var actor = await f.SeedAsync("hobbies");
        var group = await Group(f, actor);
        await using var writer = f.Open();
        await using var tx = await writer.Database.BeginTransactionAsync();
        await writer.Database.ExecuteSqlRawAsync("SELECT andril_groups.lock_group_operations()");
        await writer.Database.ExecuteSqlInterpolatedAsync($"UPDATE andril_groups.groups SET is_active=false,revision=2,archived_at_utc=statement_timestamp()-interval '720 hours'+interval '500 milliseconds',recovery_expires_at_utc=statement_timestamp()+interval '500 milliseconds' WHERE id={group.GroupId}");
        var restore = RestoreRepo(f, actor).RestoreAsync(group, Guid.NewGuid(), 2);
        await Task.Delay(1000);
        Assert.False(restore.IsCompleted);
        await tx.CommitAsync();
        Assert.Equal(GroupLifecycleOutcome.Expired, (await restore).Outcome);
        Assert.False((await Read(f, group)).Active);
        Assert.Equal(0, await Receipts(f));
    }
    private static async Task ExpiryAssessmentIsReadOnlyAndRequiresAcceptedClearedHolds()
    {
        await using var f = await SharedGroupsDatabase.CreateAsync();
        var actor = await f.SeedAsync("hobbies");
        await InitCleanup(f);
        var recent = await Archived(f, actor);
        var expired = await Archived(f, actor, 31);
        await Receipt(f, recent);
        var receipt = await Receipt(f, expired);
        Assert.Equal(GroupDeletionEligibility.NotEligible, await Repo(f, actor, null).AssessDeletionAsync(recent, 2));
        Assert.Equal(GroupDeletionEligibility.Eligible, await Repo(f, actor, null).AssessDeletionAsync(expired, 2));
        Assert.False((await Read(f, expired)).Active);
        Assert.Equal(2, (await Read(f, expired)).Revision);
        Assert.Equal(0, await Receipts(f));
        Assert.Equal(GroupDeletionEligibility.Unavailable, await new PostgresGroupLifecycleRepository(f.Options(), new CleanupAuthority(actor, receipt), new UnavailableGroupMessageActivityAuthority()).AssessDeletionAsync(expired, 2));
    }
    private static async Task HeldMissingAndCounterfeitCleanupCannotMarkTerminal()
    {
        await using var f = await SharedGroupsDatabase.CreateAsync();
        var actor = await f.SeedAsync("hobbies");
        await InitCleanup(f);
        var group = await Archived(f, actor, 31);
        await Receipt(f, group, false);
        Assert.Equal(GroupLifecycleOutcome.NotEligible, (await Repo(f, actor, null, cleared: false).CompleteDeletionAsync(group, Guid.NewGuid(), 2)).Outcome);
        Assert.Equal(GroupLifecycleOutcome.Unavailable, (await Repo(f, actor, Guid.NewGuid()).CompleteDeletionAsync(group, Guid.NewGuid(), 2)).Outcome);
        Assert.Equal(2, (await Read(f, group)).Revision);
        Assert.Equal(0, await Receipts(f));
        Assert.Equal(1, await f.CountAsync("memberships"));
    }
    private static async Task VerifiedTerminalMetadataReplaysWithoutPhysicalErasureOrSecondReceipt()
    {
        await using var f = await SharedGroupsDatabase.CreateAsync();
        var actor = await f.SeedAsync("hobbies");
        await InitCleanup(f);
        var group = await Archived(f, actor, 31);
        var receipt = await Receipt(f, group);
        var key = Guid.NewGuid();
        var repo = Repo(f, actor, receipt);
        var applied = await repo.CompleteDeletionAsync(group, key, 2);
        Assert.Equal(GroupLifecycleOutcome.Applied, applied.Outcome);
        Assert.Equal(GroupLifecycleState.Deleted, applied.Next!.State);
        Assert.True(applied.Next.DeletedAtUtc > applied.Next.RecoveryExpiresAtUtc);
        var replay = await repo.CompleteDeletionAsync(group, key, 2);
        Assert.Equal(GroupLifecycleOutcome.AlreadyApplied, replay.Outcome);
        Assert.Equal(applied.Next, replay.Next);
        Assert.Equal(1, await Receipts(f));
        Assert.Equal(1, await f.CountAsync("groups"));
        Assert.Equal(1, await f.CountAsync("memberships"));
        Assert.Equal(GroupLifecycleOutcome.NotEligible, (await repo.RestoreAsync(group, Guid.NewGuid(), 3)).Outcome);
        Assert.Equal(GroupLifecycleOutcome.Unavailable, (await Repo(f, actor, Guid.NewGuid()).CompleteDeletionAsync(group, key, 2)).Outcome);
    }
    private static async Task ConcurrentTerminalAttemptsProduceOneImmutableReceipt()
    {
        await using var f = await SharedGroupsDatabase.CreateAsync();
        var actor = await f.SeedAsync("hobbies");
        await InitCleanup(f);
        var group = await Archived(f, actor, 31);
        var receipt = await Receipt(f, group);
        var results = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Repo(f, actor, receipt).CompleteDeletionAsync(group, Guid.NewGuid(), 2)));
        Assert.Single(results, r => r.Outcome == GroupLifecycleOutcome.Applied);
        Assert.Single(results, r => r.Outcome == GroupLifecycleOutcome.Conflict);
        Assert.Equal(1, await Receipts(f));
    }
    private static async Task HoldVerificationFailureAfterAuditRollsBackTerminalWrite()
    {
        await using var f = await SharedGroupsDatabase.CreateAsync();
        var actor = await f.SeedAsync("hobbies");
        await InitCleanup(f);
        var group = await Archived(f, actor, 31);
        var receipt = await Receipt(f, group);
        var before = await Read(f, group);
        Assert.Equal(GroupLifecycleOutcome.Conflict, (await Repo(f, actor, receipt, failFinal: true).CompleteDeletionAsync(group, Guid.NewGuid(), 2)).Outcome);
        Assert.Equal(before, await Read(f, group));
        Assert.Equal(0, await Receipts(f));
        Assert.Equal(1, await f.CountAsync("memberships"));
    }
    private static async Task RestoreAndTerminalCompletionSerializeAcrossTheSameGroupFence()
    {
        await using var f = await SharedGroupsDatabase.CreateAsync();
        var actor = await f.SeedAsync("hobbies");
        await InitCleanup(f);
        foreach (var days in new[] { 1, 31 })
        {
            var group = await Archived(f, actor, days);
            var receipt = await Receipt(f, group);
            var repo = Repo(f, actor, receipt);
            var restoring = repo.RestoreAsync(group, Guid.NewGuid(), 2);
            var deleting = repo.CompleteDeletionAsync(group, Guid.NewGuid(), 2);
            await Task.WhenAll(restoring, deleting);
            if (days == 1)
            {
                Assert.Equal(GroupLifecycleOutcome.Applied, (await restoring).Outcome);
                Assert.Contains((await deleting).Outcome, new[] { GroupLifecycleOutcome.NotEligible, GroupLifecycleOutcome.Conflict });
                Assert.True((await Read(f, group)).Active);
            }
            else
            {
                Assert.Equal(GroupLifecycleOutcome.Applied, (await deleting).Outcome);
                Assert.Contains((await restoring).Outcome, new[] { GroupLifecycleOutcome.Expired, GroupLifecycleOutcome.Conflict });
                Assert.False((await Read(f, group)).Active);
            }
        }
        Assert.Equal(2, await Receipts(f));
        Assert.Equal(2, await f.CountAsync("memberships"));
    }
    private static async Task CleanupReceiptIsBoundToGroupModuleAndRevision()
    {
        await using var f = await SharedGroupsDatabase.CreateAsync();
        var actor = await f.SeedAsync("hobbies");
        await InitCleanup(f);
        var first = await Archived(f, actor, 31);
        var second = await Archived(f, actor, 31);
        var receipt = await Receipt(f, first);
        await Receipt(f, second);
        Assert.Equal(GroupLifecycleOutcome.Unavailable, (await Repo(f, actor, receipt).CompleteDeletionAsync(second, Guid.NewGuid(), 2)).Outcome);
        Assert.Equal(GroupLifecycleOutcome.Conflict, (await Repo(f, actor, receipt).CompleteDeletionAsync(first, Guid.NewGuid(), 1)).Outcome);
        Assert.Equal(0, await Receipts(f));
    }

    private static PostgresGroupLifecycleRepository Repo(SharedGroupsDatabase f, SharedGroupsDatabase.Actor actor,
        Guid? receipt, bool cleared = true, bool failFinal = false) => new(f.Options(),
            new CleanupAuthority(actor, receipt, cleared), new UnavailableGroupMessageActivityAuthority(),
            new CleanupAcceptance { FailFinal = failFinal });

    private static async Task InitCleanup(SharedGroupsDatabase f)
    {
        await using var db = f.Open();
        await db.Database.ExecuteSqlRawAsync("CREATE TABLE andril_groups.fixture_cleanup_acceptance(group_id uuid PRIMARY KEY,module text,revision bigint,receipt_id uuid,holds_cleared boolean)");
    }
    private static async Task<Guid> Receipt(SharedGroupsDatabase f, GroupLifecycleScope group, bool cleared = true)
    {
        var receipt = Guid.NewGuid();
        await using var db = f.Open();
        await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO andril_groups.fixture_cleanup_acceptance VALUES ({group.GroupId},{group.Scope.Module},2,{receipt},{cleared})");
        return receipt;
    }
    private sealed class CleanupAuthority(SharedGroupsDatabase.Actor actor, Guid? receipt, bool cleared = true) : IGroupLifecycleTransactionAuthority
    {
        private readonly Authority inner = new(actor);
        public Task<bool> PrepareAsync(GroupsDbContext db, GroupLifecycleScope group, GroupLifecycleOperation operation, CancellationToken token) => inner.PrepareAsync(db, group, operation, token);
        public async Task<GroupLifecycleAuthorization?> ReadAsync(GroupsDbContext db, GroupLifecycleSnapshot current, GroupLifecycleOperation op, CancellationToken token) =>
            (await inner.ReadAsync(db, current, op, token))! with { RetentionHoldsCleared = cleared, CleanupReceiptId = receipt };
        public Task<bool> IsCurrentAsync(GroupsDbContext db, GroupLifecycleSnapshot current, GroupLifecycleAuthorization proof, CancellationToken token) => inner.IsCurrentAsync(db, current, proof, token);
    }
    private sealed class CleanupAcceptance : IGroupLifecycleDeletionAcceptance
    {
        private int checks;
        internal bool FailFinal { get; init; }
        public async Task<bool> PrepareAsync(GroupsDbContext db, GroupLifecycleScope group, CancellationToken token)
        {
            await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(hashtextextended('m5.cleanup.fixture',0))", token);
            return true;
        }
        public async Task<bool> VerifyAsync(GroupsDbContext db, GroupLifecycleSnapshot current, GroupLifecycleAuthorization proof, bool requireReceipt, CancellationToken token)
        {
            if (FailFinal && Interlocked.Increment(ref checks) >= 2) return false;
            var revision = current.State == GroupLifecycleState.Deleted ? current.Revision - 1 : current.Revision;
            return await db.Database.SqlQuery<bool>($"SELECT EXISTS(SELECT FROM andril_groups.fixture_cleanup_acceptance WHERE group_id={current.Group.GroupId} AND module={current.Group.Scope.Module} AND revision={revision} AND holds_cleared AND (NOT {requireReceipt} OR receipt_id={proof.CleanupReceiptId})) AS \"Value\"").SingleAsync(token);
        }
    }
    private static async Task ScopedDefinerCountsAllRetainedMembersDespiteCallerRls()
    {
        await using var f = await SharedGroupsDatabase.CreateAsync();
        var owner = await f.SeedAsync("hobbies");
        var group = await f.CreateGroupAsync(owner, new("hobbies", GroupKind.Club), new("Fixture", null, false));
        await f.SeedExistingClubMembersAsync(group.Id, 50);
        await using var db = f.Open();
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE andril_groups.groups SET is_active=false,revision=revision+1,archived_at_utc=statement_timestamp(),recovery_expires_at_utc=statement_timestamp()+interval '720 hours' WHERE id={group.Id}");
        await using (var deniedTx = await db.Database.BeginTransactionAsync())
        {
            await Bind(db, owner, f.Role);
            var denied = await Assert.ThrowsAsync<PostgresException>(() => Facts(db, owner.Profile, "hobbies", group.Id));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
            await deniedTx.RollbackAsync();
        }
        var quotedRole = new NpgsqlCommandBuilder().QuoteIdentifier(f.Role);
        var grants = "GRANT SELECT ON andril_groups.memberships TO " + quotedRole + "; GRANT EXECUTE ON FUNCTION andril_groups.read_lifecycle_capacity(uuid,text,uuid) TO " + quotedRole;
        await db.Database.ExecuteSqlRawAsync(grants);
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            await Bind(db, owner, f.Role);
            var visible = await db.Database.SqlQuery<int>($"SELECT count(*)::integer AS \"Value\" FROM andril_groups.memberships").SingleAsync();
            Assert.Equal(1, visible);
            var facts = await Facts(db, owner.Profile, "hobbies", group.Id);
            Assert.Equal(owner.Profile, facts.CreatorProfileId);
            Assert.True(facts.OwnerEligible);
            Assert.Equal(1, facts.Entitlement);
            Assert.Equal(0, facts.ActiveCreatedCount);
            Assert.Equal(51, facts.ActiveMemberCount);
            Assert.Equal(50, facts.Capacity);
            await tx.CommitAsync();
        }
        Assert.Equal(51, await f.CountAsync("memberships"));
        Assert.False(db.Database.HasPendingModelChanges());
    }
    private static async Task ForeignScopeAndInactiveOwnerCannotReadFacts()
    {
        await using var f = await SharedGroupsDatabase.CreateAsync();
        var owner = await f.SeedAsync("hobbies");
        var other = await f.SeedAsync("hobbies");
        var group = await f.CreateGroupAsync(owner, new("hobbies", GroupKind.Club), new("Fixture", null, false));
        await using var db = f.Open();
        foreach (var attempt in new[] { (other, owner.Profile, "hobbies"), (other, other.Profile, "hobbies"), (owner, owner.Profile, "social") })
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            await Bind(db, attempt.Item1);
            Assert.Equal("AG403", (await Assert.ThrowsAsync<PostgresException>(() => Facts(db, attempt.Item2, attempt.Item3, group.Id))).SqlState);
            await tx.RollbackAsync();
        }
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            await Bind(db, owner);
            Assert.Equal(1, await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE andril_identity.account_module_lifecycles SET state='inactive',revision=revision+1,state_changed_at_utc=clock_timestamp() WHERE account_id={owner.Account} AND module='hobbies'"));
            await tx.CommitAsync();
        }
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            await Bind(db, owner);
            Assert.Equal("AG403", (await Assert.ThrowsAsync<PostgresException>(() => Facts(db, owner.Profile, "hobbies", group.Id))).SqlState);
            await tx.RollbackAsync();
        }
        Assert.Equal(1, await f.CountAsync("groups"));
        Assert.Equal(1, await f.CountAsync("memberships"));
    }
    private static async Task SqlOnlyMigrationRoundTripPreservesTheModelAndGroup()
    {
        await using var f = await SharedGroupsDatabase.CreateAsync();
        var owner = await f.SeedAsync("hobbies");
        var group = await f.CreateGroupAsync(owner, new("hobbies", GroupKind.Club), new("Fixture", null, false));
        await using var db = f.Open();
        Assert.Contains(await db.Database.GetAppliedMigrationsAsync(), id => id.EndsWith("_GroupLifecycleCapacityFacts", StringComparison.Ordinal));
        await db.GetService<IMigrator>().MigrateAsync("20261128181837_GroupArchivalLifecycle");
        Assert.DoesNotContain(await db.Database.GetAppliedMigrationsAsync(), id => id.EndsWith("_GroupLifecycleCapacityFacts", StringComparison.Ordinal));
        await db.Database.MigrateAsync();
        Assert.False(db.Database.HasPendingModelChanges());
        Assert.Equal(1, await f.CountAsync("groups"));
        Assert.Equal(1, await f.CountAsync("memberships"));
        await using var tx = await db.Database.BeginTransactionAsync();
        await Bind(db, owner);
        Assert.Equal(1, (await Facts(db, owner.Profile, "hobbies", group.Id)).ActiveMemberCount);
        await tx.CommitAsync();
    }

    private static async Task Bind(GroupsDbContext db, SharedGroupsDatabase.Actor actor, string? role = null)
    {
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT set_config('andril.account',{actor.Account.ToString()},true),set_config('andril.subject',{actor.Subject.ToString()},true),set_config('andril.module','hobbies',true)");
        if (role is not null) await db.Database.ExecuteSqlInterpolatedAsync($"SELECT set_config('role',{role},true)");
    }
    private static Task<CapacityFacts> Facts(GroupsDbContext db, Guid actor, string module, Guid group) =>
        db.Database.SqlQuery<CapacityFacts>($"""
            SELECT creator_profile_id AS "CreatorProfileId",owner_eligible AS "OwnerEligible",entitlement AS "Entitlement",
                active_created_count AS "ActiveCreatedCount",active_member_count AS "ActiveMemberCount",
                capacity AS "Capacity",educator_eligible AS "EducatorEligible"
            FROM andril_groups.read_lifecycle_capacity({actor},{module},{group})
            """).SingleAsync();
    private sealed record CapacityFacts(Guid CreatorProfileId, bool OwnerEligible, int Entitlement,
        long ActiveCreatedCount, long ActiveMemberCount, int Capacity, bool EducatorEligible);

    private static async Task FixtureRollingWindowEndpointsAreMeasuredWithoutTreatingMissingAsZero()
    {
        await using var f = await SharedGroupsDatabase.CreateAsync();
        var actor = await f.SeedAsync("hobbies");
        await Init(f);
        var group = await Group(f, actor);
        await Activity(f, group, 10);
        await using var db = f.Open();
        var end = await db.Database.SqlQuery<DateTimeOffset>($"SELECT clock_timestamp() AS \"Value\"").SingleAsync();
        var start = end - GroupInactivityEvaluator.MeasurementWindow;
        var source = new Messages();
        // Inclusive endpoints are an explicit synthetic fixture rule, not M4 approval.
        foreach (var (timestamp, count) in new[] { (start.AddTicks(-10), 0L), (start, 10L), (end, 10L), (end.AddTicks(10), 0L) })
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE andril_groups.fixture_message_activity SET recorded_at_utc={timestamp} WHERE group_id={group.GroupId}");
            var evidence = await source.ReadAsync(db, group, start, end, default);
            Assert.Equal(count, evidence!.QualifyingMessageCount);
            Assert.Equal(count == 0 ? GroupActivityOutcome.Inactive : GroupActivityOutcome.ThresholdSatisfied,
                GroupInactivityEvaluator.EvaluateAt(group, evidence, end));
        }
        await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM andril_groups.fixture_message_activity WHERE group_id={group.GroupId}");
        Assert.Null(await source.ReadAsync(db, group, start, end, default));
        Assert.Equal(GroupActivityOutcome.Unavailable, GroupInactivityEvaluator.EvaluateAt(group, null, end));
    }

    private static async Task ExistingRuntimeReadsConfigurationAndAdmissionDenyArchivedGroups()
    {
        await using var f = await SharedGroupsDatabase.CreateAsync();
        var actor = await f.SeedAsync("hobbies");
        var outsider = await f.SeedAsync("hobbies");
        var module = new GroupModuleScope("hobbies", GroupKind.Club);
        var created = await f.CreateGroupAsync(actor, module, new("Visible", null, true, "public"));
        var group = new GroupLifecycleScope(created.Id, module);
        Task<GroupDiscoverySnapshot?> Discover() => f.WithScopeAsync(actor, async scope =>
        {
            var reads = new PostgresGroupReadRepository(scope);
            var query = new GroupDiscoveryQuery(actor.Profile, group.Scope, "", 10);
            return await reads.WithAuthorizedReadAsync<GroupDiscoverySnapshot>(query, async (value, token) =>
            {
                Assert.Equal(GroupDiscoveryDecision.Allowed, await reads.RevalidateAsync(query, value, token));
                return value;
            });
        });
        Assert.NotNull(await f.WithEntriesAsync(actor, entries => entries.GetGroupAsync(group.GroupId, group.Scope)));
        var visible = await Discover();
        Assert.NotNull(visible);
        Assert.Contains(visible.Groups, entry => entry.Group.Id == group.GroupId);
        await Init(f);
        await Activity(f, group, 0);
        Assert.Equal(GroupLifecycleOutcome.Applied, (await Repo(f, actor).ArchiveAsync(group, Guid.NewGuid(), 1)).Outcome);
        var before = await Read(f, group);
        Assert.Null(await f.WithEntriesAsync(actor, entries => entries.GetGroupAsync(group.GroupId, group.Scope)));
        Assert.Null(await f.WithEntriesAsync(actor,
            entries => entries.UpdateAsync(group.GroupId, group.Scope, new("Denied", null, true, "public"), 2)));
        Assert.Equal(before, await Read(f, group));
        await Assert.ThrowsAsync<ProfileAccessDeniedException>(() => f.WithScopeAsync(outsider, scope =>
            new PostgresGroupMembershipTransactionRepository(scope).SubmitJoinRequestAtomicAsync(group.GroupId,
                group.Scope, outsider.Profile, DateTime.UtcNow, 2)));
        var hidden = await Discover();
        Assert.NotNull(hidden);
        Assert.Empty(hidden.Groups);
        Assert.Equal(1, await f.CountAsync("memberships"));
        Assert.Equal(0, await f.CountAsync("join_requests"));
        // These checks do not approve M4 live transport or archived product policy.
    }
}