using Andril.API.Authorization.Groups;
using Andril.Common.Accounts.Policies;
using Andril.Common.Accounts.Profiles;
using Andril.Groups.Entities;
using Andril.Groups.Interfaces;
using Andril.Groups.Policies;
using Andril.Groups.Services;
using Andril.Learning.Activities;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Common;
using Andril.Persistence.Repositories.Groups;
using Andril.Persistence.Repositories.Learning;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace Andril.IntegrationTests.Database;

public sealed class WorkstreamCLearningCirclesPostgresTests
{
    private sealed class Policies : IPolicyCatalogProvider
    {
        public PolicyCatalog GetCurrent() => new(
            new("fixture-terms-v1", "https://example.invalid/terms", "en"),
            new("fixture-privacy-v1", "https://example.invalid/privacy", "en"),
            new("fixture-community-v1", "https://example.invalid/community", "en"));
    }

    private sealed class Fixture : IAsyncDisposable
    {
        internal LearningEligibilityDatabase Eligibility { get; }
        internal SharedGroupsDatabase Groups => Eligibility.Groups;
        internal string RuntimeRole { get; } = "learning_circle_" + Guid.NewGuid().ToString("N");
        private bool roleCreated;

        private Fixture(LearningEligibilityDatabase eligibility) => Eligibility = eligibility;

        internal static async Task<Fixture> CreateAsync()
        {
            var f = new Fixture(await LearningEligibilityDatabase.CreateAsync());
            try
            {
                await using (var owner = new LearningDbContext(new DbContextOptionsBuilder<LearningDbContext>().UseNpgsql(f.Groups.Database.ConnectionString).Options))
                    await owner.Database.MigrateAsync();
                await using (var circles = new LearningCirclesDbContext(new DbContextOptionsBuilder<LearningCirclesDbContext>().UseNpgsql(f.Groups.Database.ConnectionString).Options))
                    await circles.Database.MigrateAsync();

                using var quoting = new NpgsqlCommandBuilder();
                var roleSql = quoting.QuoteIdentifier(f.RuntimeRole);
                await using var conn = f.Groups.Database.OpenAccounts();
                var roleCreateSql = $"CREATE ROLE {roleSql} NOLOGIN NOINHERIT NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE; GRANT {roleSql} TO CURRENT_USER;";
                await conn.Database.ExecuteSqlRawAsync(roleCreateSql);
                f.roleCreated = true;
                await conn.Database.ExecuteSqlRawAsync(LearningCvRuntimePermissions.GrantSql(f.RuntimeRole));
                await conn.Database.ExecuteSqlRawAsync(LearningCircleRuntimePermissions.GrantSql(f.RuntimeRole));
                return f;
            }
            catch
            {
                await f.DisposeAsync();
                throw;
            }
        }

        internal ILearningActivitiesRepository CircleStore(AccountsDbContext accounts, SharedGroupsDatabase.Actor actor)
        {
            var profiles = new PrivateProfileService(actor, actor, new AccountRepository(accounts),
                new PrivateProfileRepository(accounts), new Policies(), TimeProvider.System);
            return LearningCircleActivityPersistence.Create(accounts, actor, profiles, new Policies(), RuntimeRole);
        }

        internal async Task<T> RunGroupAsync<T>(SharedGroupsDatabase.Actor actor,
            Func<GroupManagementService, GroupMembershipOperationService, Task<T>> action)
        {
            await using var accounts = Groups.Database.OpenAccounts();
            var profileService = new SharedGroupsDatabase.FixtureProfileService(new PrivateProfileRepository(accounts), actor.Account);
            var execution = new GroupsPostgresScope(accounts, Groups.Options(), profileService, actor, Groups.Role);
            var evidence = new PostgresGroupEvidenceProvider(execution);
            var actorContext = new GroupActorContext(profileService, evidence);
            var reader = new PostgresGroupReadRepository(execution);
            var membership = new GroupMembershipOperationService(new PostgresGroupMembershipTransactionRepository(execution), evidence, actorContext);
            var management = new GroupManagementService(
                new(execution),
                new(execution),
                new GroupDiscoveryAccessService(actorContext, new GroupDiscoveryService(reader)),
                new GroupPersonalParticipationAccessService(actorContext, new GroupPersonalParticipationService(reader)),
                membership);
            return await action(management, membership);
        }

        internal async Task<GroupAdmissionTransactionResult> ApproveMemberAsync(
            SharedGroupsDatabase.Actor actor,
            Guid groupId,
            GroupModuleScope scope,
            Guid applicantProfileId)
        {
            await using var accounts = Groups.Database.OpenAccounts();
            var profileService = new SharedGroupsDatabase.FixtureProfileService(new PrivateProfileRepository(accounts), actor.Account);
            var execution = new GroupsPostgresScope(accounts, Groups.Options(), profileService, actor, Groups.Role);
            return await new PostgresGroupMembershipTransactionRepository(execution)
                .ProcessAdmissionAtomicAsync(groupId, scope, applicantProfileId, true, actor.Profile, DateTime.UtcNow);
        }

        internal async Task BlockLearningAsync(SharedGroupsDatabase.Actor actor, SharedGroupsDatabase.Actor target)
        {
            await using var db = Groups.Database.OpenAccounts();
            await using var tx = await db.Database.BeginTransactionAsync();
            await LearningPrivateCvRuntimePostgresTests.Fixture.Bind(db, actor);
            Assert.True(await db.Database.SqlQuery<bool>(
                $"SELECT andril_groups.write_authority('learning',{target.Profile},'block',true) AS \"Value\"").SingleAsync());
            await tx.CommitAsync();
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (roleCreated)
                    await Groups.Database.DropRuntimeRoleAsync(RuntimeRole);
            }
            finally
            {
                await Eligibility.DisposeAsync();
            }
        }
    }

    [Fact]
    public void LearningCirclesDbContext_HasNoPendingModelChanges()
    {
        var options = new DbContextOptionsBuilder<LearningCirclesDbContext>()
            .UseNpgsql("Host=localhost;Database=andril_test;Username=postgres;Password=postgres")
            .Options;
        using var db = new LearningCirclesDbContext(options);
        Assert.False(db.Database.HasPendingModelChanges());
    }

    [LocalPostgresFact]
    public async Task LearningCircles_BindToActiveLearningSharedGroups_SupportGoalsAndEnforceMembershipAndBlocking()
    {
        await using var f = await Fixture.CreateAsync();
        var host = await f.Groups.SeedAsync("learning");
        var member = await f.Groups.SeedAsync("learning");
        var outsider = await f.Groups.SeedAsync("learning");
        var hobbiesHost = await f.Groups.SeedAsync("hobbies");

        var learningScope = new GroupModuleScope("learning", GroupKind.Classroom);
        await f.Groups.GrantEducatorAsync(host);
        var group = await f.RunGroupAsync(host, (m, _) =>
            m.CreateAsync(learningScope, new("Backend Study Circle", "Shared goals", true, "public"), default));

        Assert.True((await f.RunGroupAsync(member, (_, ms) => ms.SubmitJoinRequestStrictAsync(group.Id, learningScope))).Success);
        Assert.Single(await f.RunGroupAsync(host, (m, _) => m.ReadPendingAsync(group.Id, learningScope, 10, default)));
        Assert.True((await f.ApproveMemberAsync(host, group.Id, learningScope, member.Profile)).MembershipCreated);

        // Hobbies Club cannot be bound as a Learning Circle.
        var club = await f.RunGroupAsync(hobbiesHost, (m, _) =>
            m.CreateAsync(new("hobbies", GroupKind.Club), new("Photo Club", null, true, "public"), default));
        await using (var hostDb = f.Groups.Database.OpenAccounts())
        {
            Assert.Equal(LearningActivityOutcome.Denied,
                (await f.CircleStore(hostDb, host).CreateAsync(LearningActivityKind.Circle, new(CircleId: club.Id))).Outcome);
        }

        // Outsider cannot bind a Learning Shared Group they do not belong to.
        await using (var outsiderDb = f.Groups.Database.OpenAccounts())
        {
            Assert.Equal(LearningActivityOutcome.Denied,
                (await f.CircleStore(outsiderDb, outsider).CreateAsync(LearningActivityKind.Circle, new(CircleId: group.Id))).Outcome);
        }

        // Host binds Circle to Learning Shared Group and adds/updates shared goal.
        LearningActivityView circleView;
        await using (var hostDb = f.Groups.Database.OpenAccounts())
        {
            var store = f.CircleStore(hostDb, host);
            var created = await store.CreateAsync(LearningActivityKind.Circle, new(CircleId: group.Id));
            Assert.Equal(LearningActivityOutcome.Saved, created.Outcome);
            var added = await store.ChangeAsync(LearningActivityKind.Circle, group.Id,
                new(LearningActivityAction.CreateGoal, created.Activity!.Revision, Text: "Ship Batch 03 cleanly"));
            Assert.Equal(LearningActivityOutcome.Saved, added.Outcome);
            circleView = added.Activity!;
            Assert.Single(circleView.Goals);
        }

        // Co-member reads the Circle and updates shared goal progress.
        await using (var memberDb = f.Groups.Database.OpenAccounts())
        {
            var memberStore = f.CircleStore(memberDb, member);
            var read = await memberStore.ReadAsync(LearningActivityKind.Circle, group.Id);
            Assert.Equal(LearningActivityOutcome.Available, read.Outcome);
            var goal = Assert.Single(read.Activity!.Goals);
            var updated = await memberStore.ChangeAsync(LearningActivityKind.Circle, group.Id,
                new(LearningActivityAction.UpdateGoalProgress, read.Activity.Revision, GoalId: goal.Id, ProgressPercent: 80));
            Assert.Equal(LearningActivityOutcome.Saved, updated.Outcome);
            Assert.Equal(80, Assert.Single(updated.Activity!.Goals).ProgressPercent);
            circleView = updated.Activity;
        }

        // Outsider sees nothing on ListAsync or ReadAsync.
        await using (var outsiderDb = f.Groups.Database.OpenAccounts())
        {
            var outsiderStore = f.CircleStore(outsiderDb, outsider);
            Assert.Equal(LearningActivityOutcome.Denied, (await outsiderStore.ReadAsync(LearningActivityKind.Circle, group.Id)).Outcome);
            Assert.Empty((await outsiderStore.ListAsync(LearningActivityKind.Circle)).Activities!);
        }

        // New joiner immediately gains access via Shared Groups membership without client overrides.
        var newcomer = await f.Groups.SeedAsync("learning");
        Assert.True((await f.RunGroupAsync(newcomer, (_, ms) => ms.SubmitJoinRequestStrictAsync(group.Id, learningScope))).Success);
        Assert.Single(await f.RunGroupAsync(host, (m, _) => m.ReadPendingAsync(group.Id, learningScope, 10, default)));
        Assert.True((await f.ApproveMemberAsync(host, group.Id, learningScope, newcomer.Profile)).MembershipCreated);

        await using (var newcomerDb = f.Groups.Database.OpenAccounts())
        {
            var newcomerRead = await f.CircleStore(newcomerDb, newcomer).ReadAsync(LearningActivityKind.Circle, group.Id);
            Assert.Equal(LearningActivityOutcome.Available, newcomerRead.Outcome);
            Assert.Equal(80, Assert.Single(newcomerRead.Activity!.Goals).ProgressPercent);
        }

        // Departed member immediately loses access.
        Assert.True((await f.RunGroupAsync(newcomer, (_, ms) => ms.LeaveGroupStrictAsync(group.Id, learningScope))).EntityRemoved);
        await using (var newcomerDbAfter = f.Groups.Database.OpenAccounts())
        {
            Assert.Equal(LearningActivityOutcome.Denied,
                (await f.CircleStore(newcomerDbAfter, newcomer).ReadAsync(LearningActivityKind.Circle, group.Id)).Outcome);
            Assert.Empty((await f.CircleStore(newcomerDbAfter, newcomer).ListAsync(LearningActivityKind.Circle)).Activities!);
        }

        // Block between active members immediately blocks Circle interaction.
        await f.BlockLearningAsync(member, host);
        await using (var hostDbAfterBlock = f.Groups.Database.OpenAccounts())
        {
            Assert.Equal(LearningActivityOutcome.Denied,
                (await f.CircleStore(hostDbAfterBlock, host).ReadAsync(LearningActivityKind.Circle, group.Id)).Outcome);
        }
    }
}
