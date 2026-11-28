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
    }

    private sealed record Shape(bool Active, long Revision, DateTimeOffset? Archived, DateTimeOffset? Expires, DateTimeOffset? Deleted);
}
