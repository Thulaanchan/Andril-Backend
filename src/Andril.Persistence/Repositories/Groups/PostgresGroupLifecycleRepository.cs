using System.Data;
using Andril.Groups.Entities;
using Andril.Groups.Lifecycle;
using Andril.Groups.Policies;
using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;

namespace Andril.Persistence.Repositories.Groups;

/// <summary>Explicit host-supplied authority; no live binding or default grant.
/// Resolve canonical M2 identity/worker authority and account fences in PrepareAsync,
/// before the canonical Group fence. Read operation-specific module, archived-access,
/// eligibility and moderation policy under that fence. Hold all revocation fences
/// until outer commit. Callbacks use this transaction, never commit it, and must not
/// mutate the Group. IsCurrentAsync checks authority sources, not the Group revision
/// changed by this repository's own write. Missing accepted policy returns unavailable.</summary>
public interface IGroupLifecycleTransactionAuthority
{
    Task<bool> PrepareAsync(GroupsDbContext database, GroupLifecycleScope group,
        GroupLifecycleOperation operation, CancellationToken cancellationToken);
    Task<GroupLifecycleAuthorization?> ReadAsync(GroupsDbContext database, GroupLifecycleSnapshot current,
        GroupLifecycleOperation operation, CancellationToken cancellationToken);
    Task<bool> IsCurrentAsync(GroupsDbContext database, GroupLifecycleSnapshot admitted,
        GroupLifecycleAuthorization evidence, CancellationToken cancellationToken);
}

/// <summary>Additional atomic admission protocol on the SAME M4 activity reader.
/// Acquire all qualifying-message writer fences on the existing transaction before
/// the repository reads database time. Writers must share the accepted canonical
/// Group/activity lock order. Hold through outer commit; a revision alone is not a
/// fence. This is an integration requirement, not a second message source.</summary>
public interface IGroupArchivalActivityFence
{
    Task<bool> AcquireForArchivalAsync(GroupsDbContext database, GroupLifecycleScope group,
        CancellationToken cancellationToken);
}

public enum GroupDeletionEligibility { Unavailable, Denied, Conflict, NotEligible, BoundaryPolicyPending, Eligible }

/// <summary>Accepted M2/M4/M6 cleanup/retention boundary; no production implementation.
/// PrepareAsync acquires ALL canonical retention, security, moderation and cleanup
/// revocation fences in the agreed account-before-Group lock order and holds them
/// through outer commit. VerifyAsync checks current authoritative holds and source
/// revisions, scope and immutable cleanup receipt (when required) on THIS transaction.
/// A receipt must attest accepted cleanup of owned communication/media references
/// and required audit preservation, never infer cleanup from inactivity or a UUID.
/// Replay verifies the original receipt against terminal state without repeating
/// cleanup. Callbacks do not commit, perform network/provider effects or erase data.
/// Actual cleanup remains owned by an accepted coordinator; this repository only
/// marks terminal metadata after verification. No physical Group deletion is enabled.</summary>
public interface IGroupLifecycleDeletionAcceptance
{
    Task<bool> PrepareAsync(GroupsDbContext database, GroupLifecycleScope group, CancellationToken cancellationToken);
    Task<bool> VerifyAsync(GroupsDbContext database, GroupLifecycleSnapshot current,
        GroupLifecycleAuthorization evidence, bool requireCleanupReceipt, CancellationToken cancellationToken);
}

public sealed class UnavailableGroupLifecycleTransactionAuthority : IGroupLifecycleTransactionAuthority
{
    public Task<bool> PrepareAsync(GroupsDbContext database, GroupLifecycleScope group,
        GroupLifecycleOperation operation, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(false);
    }
    public Task<GroupLifecycleAuthorization?> ReadAsync(GroupsDbContext database, GroupLifecycleSnapshot current,
        GroupLifecycleOperation operation, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<GroupLifecycleAuthorization?>(null);
    }
    public Task<bool> IsCurrentAsync(GroupsDbContext database, GroupLifecycleSnapshot admitted,
        GroupLifecycleAuthorization evidence, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(false);
    }
}

/// <summary>Dormant, explicitly composed lifecycle persistence on the existing Group.
/// No scheduler, runtime grants, HTTP routes or production authority registration.
/// Exceptions including ambiguous commits propagate; no automatic retry. Reconcile
/// using the same request key and fresh authority. External callbacks perform only
/// accepted database work under this transaction; no provider/network side effects.</summary>
public sealed class PostgresGroupLifecycleRepository(
    DbContextOptions<GroupsDbContext> options,
    IGroupLifecycleTransactionAuthority authority,
    IGroupMessageActivityAuthority messages,
    IGroupLifecycleDeletionAcceptance? deletion = null)
{
    public Task<GroupLifecycleDecision> ArchiveAsync(GroupLifecycleScope group, Guid requestId,
        long expectedRevision, CancellationToken cancellationToken = default) =>
        ExecuteAsync(group, GroupLifecycleOperation.Archive, requestId, expectedRevision, cancellationToken);

    public Task<GroupLifecycleDecision> RestoreAsync(GroupLifecycleScope group, Guid requestId,
        long expectedRevision, CancellationToken cancellationToken = default) =>
        ExecuteAsync(group, GroupLifecycleOperation.Restore, requestId, expectedRevision, cancellationToken);

    public Task<GroupLifecycleDecision> CompleteDeletionAsync(GroupLifecycleScope group, Guid requestId,
        long expectedRevision, CancellationToken cancellationToken = default) =>
        ExecuteAsync(group, GroupLifecycleOperation.CompleteDeletion, requestId, expectedRevision, cancellationToken);

    /// <summary>
    /// Retrieves candidate groups eligible for dormancy or deletion evaluation (active or archived) up to the specified bounded batch size.
    /// Fair bounded processing prioritizes overdue recovery deadlines, then archival timestamps, then revisions.
    /// </summary>
    public async Task<IReadOnlyList<GroupLifecycleSnapshot>> GetDormancyCandidatesAsync(
        int batchSize,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var bound = Math.Clamp(batchSize, 1, 200);
        ArgumentNullException.ThrowIfNull(options);
        await using var db = new GroupsDbContext(options);
        var records = await db.Set<GroupRecord>()
            .AsNoTracking()
            .Where(r => (r.IsActive && r.ArchivedAtUtc == null && r.DeletedAtUtc == null)
                     || (!r.IsActive && r.ArchivedAtUtc != null && r.DeletedAtUtc == null))
            .OrderBy(r => r.RecoveryExpiresAtUtc.HasValue ? 0 : 1)
            .ThenBy(r => r.RecoveryExpiresAtUtc)
            .ThenBy(r => r.Revision)
            .Take(bound)
            .ToListAsync(cancellationToken);

        return records.Select(r =>
        {
            var scope = new GroupLifecycleScope(r.Id, new GroupModuleScope(r.Module, (GroupKind)r.Kind));
            var state = r.DeletedAtUtc.HasValue
                ? GroupLifecycleState.Deleted
                : (r.ArchivedAtUtc.HasValue ? GroupLifecycleState.Archived : GroupLifecycleState.Active);
            return new GroupLifecycleSnapshot(scope, state, r.Revision, r.ArchivedAtUtc, r.RecoveryExpiresAtUtc, r.DeletedAtUtc);
        }).ToList();
    }

    /// <summary>
    /// Retrieves candidate archived groups eligible for permanent deletion evaluation up to the specified bounded batch size.
    /// </summary>
    public async Task<IReadOnlyList<GroupLifecycleSnapshot>> GetArchivedCandidatesAsync(
        int batchSize,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var bound = Math.Clamp(batchSize, 1, 200);
        ArgumentNullException.ThrowIfNull(options);
        await using var db = new GroupsDbContext(options);
        var records = await db.Set<GroupRecord>()
            .AsNoTracking()
            .Where(r => !r.IsActive && r.ArchivedAtUtc != null && r.DeletedAtUtc == null)
            .OrderBy(r => r.RecoveryExpiresAtUtc)
            .ThenBy(r => r.Revision)
            .Take(bound)
            .ToListAsync(cancellationToken);

        return records.Select(r =>
        {
            var scope = new GroupLifecycleScope(r.Id, new GroupModuleScope(r.Module, (GroupKind)r.Kind));
            return new GroupLifecycleSnapshot(scope, GroupLifecycleState.Archived, r.Revision, r.ArchivedAtUtc, r.RecoveryExpiresAtUtc, r.DeletedAtUtc);
        }).ToList();
    }

    /// <summary>
    /// Retrieves authoritative M4 rolling activity evidence for the specified group using database time.
    /// </summary>
    public async Task<GroupMessageActivity?> GetMessageActivityEvidenceAsync(
        GroupLifecycleScope group,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (group?.GroupId is not Guid id || id == Guid.Empty || group.Scope is null) return null;
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(messages);
        await using var db = new GroupsDbContext(options);
        var now = await DatabaseTimeAsync(db, cancellationToken);
        return await messages.ReadAsync(db, group, now - GroupInactivityEvaluator.MeasurementWindow, now, cancellationToken);
    }

    // An eligibility assessment is not cleanup authorization or a state change.
    public async Task<GroupDeletionEligibility> AssessDeletionAsync(GroupLifecycleScope group,
        long expectedRevision, CancellationToken cancellationToken = default)
    {
        var result = await ExecuteAsync(group, GroupLifecycleOperation.CompleteDeletion, Guid.Empty,
            expectedRevision, cancellationToken, assessOnly: true);
        return result.Outcome switch
        {
            GroupLifecycleOutcome.Applied => GroupDeletionEligibility.Eligible,
            GroupLifecycleOutcome.Denied => GroupDeletionEligibility.Denied,
            GroupLifecycleOutcome.Conflict => GroupDeletionEligibility.Conflict,
            GroupLifecycleOutcome.NotEligible => GroupDeletionEligibility.NotEligible,
            GroupLifecycleOutcome.BoundaryPolicyPending => GroupDeletionEligibility.BoundaryPolicyPending,
            _ => GroupDeletionEligibility.Unavailable
        };
    }

    private async Task<GroupLifecycleDecision> ExecuteAsync(GroupLifecycleScope group, GroupLifecycleOperation operation,
        Guid requestId, long expectedRevision, CancellationToken token, bool assessOnly = false)
    {
        token.ThrowIfCancellationRequested();
        if (group?.GroupId is not Guid id || id == Guid.Empty || group.Scope is null
            || (!assessOnly && requestId == Guid.Empty) || expectedRevision <= 0)
            return new(GroupLifecycleOutcome.Denied);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(authority);
        ArgumentNullException.ThrowIfNull(messages);
        await using var db = new GroupsDbContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
        if (!await authority.PrepareAsync(db, group, operation, token))
            return new(GroupLifecycleOutcome.Unavailable);

        if (operation == GroupLifecycleOperation.CompleteDeletion
            && (deletion is null || !await deletion.PrepareAsync(db, group, token)))
            return new(GroupLifecycleOutcome.Unavailable);

        await db.Database.ExecuteSqlRawAsync("SELECT andril_groups.lock_group_operations()", token);
        // Acquire before the clock/window is captured: a message committed while
        // waiting for the source fence must be included in the measured window.
        if (operation == GroupLifecycleOperation.Archive
            && (messages is not IGroupArchivalActivityFence fence
                || !await fence.AcquireForArchivalAsync(db, group, token)))
            return new(GroupLifecycleOutcome.Unavailable);

        var row = await db.Set<GroupRecord>().FromSqlInterpolated($"""
            SELECT * FROM andril_groups.groups
            WHERE id={group.GroupId} AND module={group.Scope.Module} AND kind={(int)group.Scope.GroupKind}
            FOR UPDATE
            """).AsNoTracking().SingleOrDefaultAsync(token);
        if (row is null) return new(GroupLifecycleOutcome.Denied);
        var current = Snapshot(group, row);
        if (!GroupLifecyclePolicy.Valid(current)) return new(GroupLifecycleOutcome.Unavailable);
        var proof = await authority.ReadAsync(db, current, operation, token);
        if (proof is null || proof.Status == GroupLifecycleAuthorityStatus.Unavailable)
            return new(GroupLifecycleOutcome.Unavailable);
        if (proof.Status != GroupLifecycleAuthorityStatus.Granted || proof.EvidenceId == Guid.Empty
            || proof.Group != group || proof.Operation != operation)
            return new(GroupLifecycleOutcome.Denied);
        if (proof.GroupRevision != current.Revision) return new(GroupLifecycleOutcome.Conflict);

        var receipt = await db.Set<GroupLifecycleReceiptRecord>().AsNoTracking().SingleOrDefaultAsync(
            saved => saved.GroupId == group.GroupId && saved.Module == group.Scope.Module && saved.RequestId == requestId, token);
        if (!assessOnly && receipt is not null)
        {
            var recorded = new GroupLifecycleSnapshot(group, (GroupLifecycleState)receipt.State, receipt.Revision,
                receipt.ArchivedAtUtc, receipt.RecoveryExpiresAtUtc, receipt.DeletedAtUtc);
            if (receipt.ExpectedRevision != expectedRevision || receipt.Operation != (int)operation
                || recorded != current || !GroupLifecyclePolicy.Valid(recorded))
                return new(GroupLifecycleOutcome.Conflict);
            if (operation == GroupLifecycleOperation.CompleteDeletion
                && (!proof.RetentionHoldsCleared || proof.CleanupReceiptId != receipt.CleanupReceiptId
                    || proof.CleanupReceiptId is not Guid cleanup || cleanup == Guid.Empty
                    || !await deletion!.VerifyAsync(db, current, proof, true, token)))
                return new(GroupLifecycleOutcome.Unavailable);
            if (!await authority.IsCurrentAsync(db, current, proof, token))
                return new(GroupLifecycleOutcome.Denied);
            await transaction.CommitAsync(token);
            return new(GroupLifecycleOutcome.AlreadyApplied, current);
        }
        if (expectedRevision != current.Revision) return new(GroupLifecycleOutcome.Conflict);

        // Capacity readers acquire canonical entitlement/eligibility locks before
        // time is captured. Waiting for those locks cannot extend recovery.
        CapacityFacts? capacity = null;
        if (operation == GroupLifecycleOperation.Restore)
        {
            capacity = await ReadCapacityAsync(db, group, row.CreatorProfileId, token);
            var capacityOutcome = CheckCapacity(group, row.CreatorProfileId, capacity);
            if (capacityOutcome is { } denied) return new(denied);
        }
        if (operation == GroupLifecycleOperation.CompleteDeletion)
        {
            if (!proof.RetentionHoldsCleared) return new(GroupLifecycleOutcome.NotEligible);
            if (!await deletion!.VerifyAsync(db, current, proof, !assessOnly, token))
                return new(GroupLifecycleOutcome.Unavailable);
        }
        var now = await DatabaseTimeAsync(db, token);
        if (assessOnly)
        {
            if (current.State != GroupLifecycleState.Archived) return new(GroupLifecycleOutcome.NotEligible);
            if (now < current.ArchivedAtUtc) return new(GroupLifecycleOutcome.Unavailable);
            if (now == current.RecoveryExpiresAtUtc) return new(GroupLifecycleOutcome.BoundaryPolicyPending);
            if (now < current.RecoveryExpiresAtUtc) return new(GroupLifecycleOutcome.NotEligible);
            if (!await deletion!.VerifyAsync(db, current, proof, false, token)
                || !await authority.IsCurrentAsync(db, current, proof, token))
                return new(GroupLifecycleOutcome.Conflict);
            await transaction.CommitAsync(token);
            return new(GroupLifecycleOutcome.Applied);
        }
        GroupMessageActivity? activity = null;
        if (operation == GroupLifecycleOperation.Archive)
        {
            activity = await messages.ReadAsync(db, group, now - GroupInactivityEvaluator.MeasurementWindow, now, token);
            var assessment = GroupInactivityEvaluator.EvaluateAt(group, activity, now);
            if (assessment == GroupActivityOutcome.Unavailable) return new(GroupLifecycleOutcome.Unavailable);
            if (assessment != GroupActivityOutcome.Inactive) return new(GroupLifecycleOutcome.NotEligible);
        }
        var decision = GroupLifecyclePolicy.Decide(current, operation, expectedRevision, proof, now);
        if (decision.Outcome != GroupLifecycleOutcome.Applied || decision.Next is not { } next) return decision;
        if ((activity is not null && !await messages.IsCurrentAsync(db, activity, token))
            || !await authority.IsCurrentAsync(db, current, proof, token))
            return new(GroupLifecycleOutcome.Conflict);

        var changed = await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE andril_groups.groups
            SET is_active={next.State == GroupLifecycleState.Active}, revision={next.Revision},
                archived_at_utc={next.ArchivedAtUtc}, recovery_expires_at_utc={next.RecoveryExpiresAtUtc},
                deleted_at_utc={next.DeletedAtUtc}
            WHERE id={group.GroupId} AND module={group.Scope.Module} AND kind={(int)group.Scope.GroupKind}
                AND revision={current.Revision}
            """, token);
        if (changed != 1) return new(GroupLifecycleOutcome.Conflict);
        db.Set<GroupLifecycleReceiptRecord>().Add(new()
        {
            GroupId = group.GroupId, Module = group.Scope.Module, RequestId = requestId,
            Operation = (int)operation, State = (int)next.State, ExpectedRevision = expectedRevision,
            Revision = next.Revision, EvidenceId = proof.EvidenceId, ActivityEvidenceId = activity?.EvidenceId,
            CleanupReceiptId = operation == GroupLifecycleOperation.CompleteDeletion ? proof.CleanupReceiptId : null,
            RecordedAtUtc = now, ArchivedAtUtc = next.ArchivedAtUtc,
            RecoveryExpiresAtUtc = next.RecoveryExpiresAtUtc, DeletedAtUtc = next.DeletedAtUtc
        });
        await db.SaveChangesAsync(token);
        if ((activity is not null && !await messages.IsCurrentAsync(db, activity, token))
            || !await authority.IsCurrentAsync(db, current, proof, token))
            return new(GroupLifecycleOutcome.Conflict);
        if (operation == GroupLifecycleOperation.CompleteDeletion
            && !await deletion!.VerifyAsync(db, current, proof, true, token))
            return new(GroupLifecycleOutcome.Conflict);
        if (capacity is not null)
        {
            var final = await ReadCapacityAsync(db, group, row.CreatorProfileId, token);
            if (final is null || final != capacity with { ActiveCreatedCount = capacity.ActiveCreatedCount + 1 })
                return new(GroupLifecycleOutcome.Conflict);
            // Restoring the Group adds one active created Group, not a new member.
            // Recheck the recovery deadline immediately before commit as well.
            var finalTime = await DatabaseTimeAsync(db, token);
            var finalDecision = GroupLifecyclePolicy.Decide(current, operation, expectedRevision, proof, finalTime);
            if (finalDecision.Outcome != GroupLifecycleOutcome.Applied) return finalDecision;
        }
        await transaction.CommitAsync(token);
        return decision;
    }

    private static Task<DateTimeOffset> DatabaseTimeAsync(GroupsDbContext db, CancellationToken token) =>
        db.Database.SqlQuery<DateTimeOffset>($"SELECT clock_timestamp() AS \"Value\"").SingleAsync(token);

    private static Task<CapacityFacts?> ReadCapacityAsync(GroupsDbContext db, GroupLifecycleScope group,
        Guid creator, CancellationToken token) => db.Database.SqlQuery<CapacityFacts>($"""
            SELECT creator_profile_id AS "Creator", owner_eligible AS "OwnerEligible", entitlement AS "Entitlement",
                active_created_count AS "ActiveCreatedCount", active_member_count AS "ActiveMemberCount",
                capacity AS "Capacity", educator_eligible AS "EducatorEligible"
            FROM andril_groups.read_lifecycle_capacity({creator},{group.Scope.Module},{group.GroupId})
            """).SingleOrDefaultAsync(token);

    private static GroupLifecycleOutcome? CheckCapacity(GroupLifecycleScope group, Guid creator, CapacityFacts? facts)
    {
        if (facts is null || facts.Creator != creator || facts.ActiveCreatedCount < 0 || facts.ActiveMemberCount < 0)
            return GroupLifecycleOutcome.Unavailable;
        if (!facts.OwnerEligible || !facts.EducatorEligible) return GroupLifecycleOutcome.Denied;
        var limits = GroupLimitPolicy.Resolve(group.Scope, facts.Entitlement switch
        {
            1 => GroupEntitlementStanding.Free,
            2 => GroupEntitlementStanding.Premium,
            3 => GroupEntitlementStanding.Downgraded,
            _ => GroupEntitlementStanding.Unknown
        });
        if (limits is null || facts.Capacity != limits.MembershipCapacity)
            return GroupLifecycleOutcome.Unavailable;
        // Over-capacity restoration after downgrade needs a separate accepted policy.
        // Retain every membership and leave that operation dormant.
        if (facts.ActiveMemberCount > limits.MembershipCapacity) return GroupLifecycleOutcome.Unavailable;
        if (facts.ActiveCreatedCount == long.MaxValue) return GroupLifecycleOutcome.Unavailable;
        return limits.MaximumActiveCreatedGroupsPerModule is int quota && facts.ActiveCreatedCount >= quota
            ? GroupLifecycleOutcome.NotEligible : null;
    }

    private sealed record CapacityFacts(Guid Creator, bool OwnerEligible, int Entitlement,
        long ActiveCreatedCount, long ActiveMemberCount, int Capacity, bool EducatorEligible);

    private static GroupLifecycleSnapshot Snapshot(GroupLifecycleScope group, GroupRecord row)
    {
        var state = row.IsActive
            ? row.ArchivedAtUtc is null && row.RecoveryExpiresAtUtc is null && row.DeletedAtUtc is null
                ? GroupLifecycleState.Active : GroupLifecycleState.Unavailable
            : row.DeletedAtUtc is not null ? GroupLifecycleState.Deleted
                : row.ArchivedAtUtc is not null ? GroupLifecycleState.Archived : GroupLifecycleState.Unavailable;
        return new(group, state, row.Revision, row.ArchivedAtUtc, row.RecoveryExpiresAtUtc, row.DeletedAtUtc);
    }
}
