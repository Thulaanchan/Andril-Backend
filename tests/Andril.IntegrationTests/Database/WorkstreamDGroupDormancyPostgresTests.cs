using Andril.Groups.Entities;
using Andril.Groups.Lifecycle;
using Andril.Groups.Policies;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Groups;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Andril.IntegrationTests.Database;

public sealed class WorkstreamDGroupDormancyPostgresTests
{
    [LocalPostgresFact]
    public async Task GroupDormancyAuthorities_ReadChatActivity_ArchiveAndRestore_WhileHoldingPermanentDeletion()
    {
        await using var store = await SocialLifecycleDatabase.CreateAsync();
        await using (var groups = new GroupsDbContext(
            new DbContextOptionsBuilder<GroupsDbContext>().UseNpgsql(store.Database.ConnectionString).Options))
        {
            await groups.Database.MigrateAsync();
        }
        await using (var messaging = new MessagingStoreDbContext(
            new DbContextOptionsBuilder<MessagingStoreDbContext>().UseNpgsql(store.Database.ConnectionString).Options))
        {
            await messaging.Database.MigrateAsync();
        }

        var actor = await SocialQuestionnaireHttpPostgresTests.SeedAsync(store, active: true, minor: false, module: "hobbies");
        var groupId = Guid.NewGuid();
        var groupOptions = new DbContextOptionsBuilder<GroupsDbContext>().UseNpgsql(store.Database.ConnectionString).Options;

        await using (var groups = new GroupsDbContext(groupOptions))
        {
            await groups.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO andril_groups.groups(id, module, kind, name, creator_profile_id, visibility, is_discoverable, is_active, is_open, revision)
                VALUES ({groupId}, 'hobbies', 2, 'Dormancy Test Club', {actor.Profile}, 'public', true, true, true, 1);
                """);
        }

        var repo = new PostgresGroupLifecycleRepository(
            groupOptions,
            new PostgresGroupLifecycleTransactionAuthority(),
            new PostgresGroupMessageActivityAuthority());

        var scope = new GroupLifecycleScope(groupId, new GroupModuleScope("hobbies", GroupKind.Club));

        // Fewer than 10 messages in rolling 30 days -> Archive succeeds:
        var archived = await repo.ArchiveAsync(scope, Guid.NewGuid(), expectedRevision: 1);
        Assert.Equal(GroupLifecycleOutcome.Applied, archived.Outcome);
        Assert.Equal(GroupLifecycleState.Archived, archived.Next!.State);

        // Permanent deletion stays held without explicit deletion acceptance:
        var deleted = await repo.CompleteDeletionAsync(scope, Guid.NewGuid(), expectedRevision: 2);
        Assert.NotEqual(GroupLifecycleOutcome.Applied, deleted.Outcome);

        // Restore within 30-day recovery period succeeds:
        var restored = await repo.RestoreAsync(scope, Guid.NewGuid(), expectedRevision: 2);
        Assert.Equal(GroupLifecycleOutcome.Applied, restored.Outcome);
        Assert.Equal(GroupLifecycleState.Active, restored.Next!.State);
    }
}
