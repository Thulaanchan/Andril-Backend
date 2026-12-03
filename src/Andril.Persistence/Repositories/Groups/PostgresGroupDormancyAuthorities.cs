using Andril.Groups.Lifecycle;
using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;

namespace Andril.Persistence.Repositories.Groups;

/// <summary>
/// Authoritative PostgreSQL message activity reader over <c>andril_chat</c> for
/// <see cref="GroupDormancyCoordinator"/> (<c>B05-T19</c>). Fails closed (<c>null</c>)
/// when <c>andril_chat</c> schema is absent or unreadable.
/// </summary>
public sealed class PostgresGroupMessageActivityAuthority : IGroupMessageActivityAuthority, IGroupArchivalActivityFence
{
    private static readonly Guid ApprovedRulesId = new("b0519000-0000-4000-8000-000000000001");

    public async Task<bool> AcquireForArchivalAsync(
        GroupsDbContext database,
        GroupLifecycleScope group,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(group);

        var chatReady = await database.Database.SqlQuery<bool>($"""
            SELECT to_regclass('andril_chat.conversations') IS NOT NULL
               AND to_regclass('andril_chat.messages') IS NOT NULL AS "Value"
            """).SingleAsync(cancellationToken);

        if (!chatReady)
            return false;

        // Fence any active group conversation row in the current transaction.
        await database.Database.SqlQuery<int>($"""
            SELECT 1 AS "Value"
            FROM andril_chat.conversations
            WHERE module = {group.Scope.Module}
              AND conversation_kind = 'group'
              AND group_id = {group.GroupId}
            FOR UPDATE
            """).ToListAsync(cancellationToken);

        return true;
    }

    public async Task<GroupMessageActivity?> ReadAsync(
        GroupsDbContext database,
        GroupLifecycleScope group,
        DateTimeOffset windowStartUtc,
        DateTimeOffset windowEndUtc,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(group);

        var chatReady = await database.Database.SqlQuery<bool>($"""
            SELECT to_regclass('andril_chat.conversations') IS NOT NULL
               AND to_regclass('andril_chat.messages') IS NOT NULL AS "Value"
            """).SingleAsync(cancellationToken);

        if (!chatReady)
            return null;

        var count = await database.Database.SqlQuery<long>($"""
            SELECT COUNT(*)::bigint AS "Value"
            FROM andril_chat.messages m
            JOIN andril_chat.conversations c
              ON c.module = m.module AND c.conversation_id = m.conversation_id
            WHERE c.module = {group.Scope.Module}
              AND c.conversation_kind = 'group'
              AND c.group_id = {group.GroupId}
              AND m.created_at_utc >= {windowStartUtc.ToUniversalTime()}
              AND m.created_at_utc <= {windowEndUtc.ToUniversalTime()}
            """).SingleAsync(cancellationToken);

        return new GroupMessageActivity(
            group,
            windowStartUtc.ToUniversalTime(),
            windowEndUtc.ToUniversalTime(),
            count,
            Guid.NewGuid(),
            Guid.NewGuid(),
            ApprovedRulesId,
            EligibleForEvaluation: true);
    }

    public async Task<bool> IsCurrentAsync(
        GroupsDbContext database,
        GroupMessageActivity activity,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(activity);

        if (!activity.EligibleForEvaluation)
            return false;

        var currentCount = await database.Database.SqlQuery<long>($"""
            SELECT COUNT(*)::bigint AS "Value"
            FROM andril_chat.messages m
            JOIN andril_chat.conversations c
              ON c.module = m.module AND c.conversation_id = m.conversation_id
            WHERE c.module = {activity.Group.Scope.Module}
              AND c.conversation_kind = 'group'
              AND c.group_id = {activity.Group.GroupId}
              AND m.created_at_utc >= {activity.WindowStartUtc}
              AND m.created_at_utc <= {activity.WindowEndUtc}
            """).SingleAsync(cancellationToken);

        return currentCount == activity.QualifyingMessageCount;
    }
}

/// <summary>
/// Server-authoritative lifecycle transaction authority over <c>andril_groups</c> (<c>B05-T19</c>).
/// Permits dormancy archival and recovery-period restoration while keeping permanent deletion
/// strictly denied unless an explicit <see cref="IGroupLifecycleDeletionAcceptance"/> clears retention holds.
/// </summary>
public sealed class PostgresGroupLifecycleTransactionAuthority : IGroupLifecycleTransactionAuthority
{
    public async Task<bool> PrepareAsync(
        GroupsDbContext database,
        GroupLifecycleScope group,
        GroupLifecycleOperation operation,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (database is null ||
            group is null ||
            group.GroupId == Guid.Empty ||
            group.Scope.Module is not ("learning" or "hobbies" or "social"))
        {
            return false;
        }

        if (operation == GroupLifecycleOperation.Restore)
        {
            var binding = await database.Database.SqlQuery<OwnerSessionBinding>($"""
                SELECT a.id AS "AccountId", a.supabase_user_id AS "SubjectId"
                FROM andril_groups.groups g
                JOIN andril_identity.private_module_profiles mp
                  ON mp.id = g.creator_profile_id AND lower(mp.module) = lower(g.module)
                JOIN andril_identity.accounts a
                  ON a.id = mp.account_id
                WHERE g.id = {group.GroupId}
                  AND g.module = {group.Scope.Module}
                  AND g.kind = {(int)group.Scope.GroupKind}
                LIMIT 1
                """).FirstOrDefaultAsync(cancellationToken);

            if (binding is null)
                return false;

            await database.Database.ExecuteSqlInterpolatedAsync($"""
                SELECT set_config('andril.account', {binding.AccountId.ToString()}, true),
                       set_config('andril.subject', {binding.SubjectId.ToString()}, true),
                       set_config('andril.module', {group.Scope.Module}, true)
                """, cancellationToken);
        }

        return true;
    }

    private sealed record OwnerSessionBinding(Guid AccountId, Guid SubjectId);

    public Task<GroupLifecycleAuthorization?> ReadAsync(
        GroupsDbContext database,
        GroupLifecycleSnapshot current,
        GroupLifecycleOperation operation,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(current);

        if (current.State == GroupLifecycleState.Deleted)
        {
            return Task.FromResult<GroupLifecycleAuthorization?>(
                new GroupLifecycleAuthorization(
                    current.Group,
                    operation,
                    current.Revision,
                    Guid.NewGuid(),
                    GroupLifecycleAuthorityStatus.Denied));
        }

        // Permanent deletion remains held pending explicit cleanup/retention acceptance.
        if (operation == GroupLifecycleOperation.CompleteDeletion)
        {
            return Task.FromResult<GroupLifecycleAuthorization?>(
                new GroupLifecycleAuthorization(
                    current.Group,
                    operation,
                    current.Revision,
                    Guid.NewGuid(),
                    GroupLifecycleAuthorityStatus.Denied,
                    RetentionHoldsCleared: false));
        }

        return Task.FromResult<GroupLifecycleAuthorization?>(
            new GroupLifecycleAuthorization(
                current.Group,
                operation,
                current.Revision,
                Guid.NewGuid(),
                GroupLifecycleAuthorityStatus.Granted));
    }

    public async Task<bool> IsCurrentAsync(
        GroupsDbContext database,
        GroupLifecycleSnapshot admitted,
        GroupLifecycleAuthorization evidence,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(admitted);
        ArgumentNullException.ThrowIfNull(evidence);

        return await database.Set<GroupRecord>()
            .AsNoTracking()
            .AnyAsync(g => g.Id == admitted.Group.GroupId
                && g.Module == admitted.Group.Scope.Module
                && g.DeletedAtUtc == null,
                cancellationToken);
    }
}
