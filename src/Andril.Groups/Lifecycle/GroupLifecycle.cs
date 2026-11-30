using System.Text.Json.Serialization;
using Andril.Groups.Entities;

namespace Andril.Groups.Lifecycle;

public enum GroupLifecycleState { Active = 1, Archived = 2, Deleted = 3, Unavailable = 4 }
public enum GroupLifecycleOperation { Archive = 1, Restore = 2, CompleteDeletion = 3 }
public enum GroupLifecycleAuthorityStatus { Unavailable = 0, Denied = 1, Granted = 2 }
public enum GroupLifecycleOutcome { Applied, Denied, Unavailable, Conflict, Expired, BoundaryPolicyPending, NotEligible, AlreadyApplied }

// Value references/projections of the existing Group, not a second Group entity.
public sealed record GroupLifecycleScope(
    [property: JsonIgnore] Guid GroupId,
    [property: JsonIgnore] GroupModuleScope Scope)
{
    public override string ToString() => "GroupLifecycleScope [private]";
}

public sealed record GroupLifecycleSnapshot(
    [property: JsonIgnore] GroupLifecycleScope Group,
    [property: JsonIgnore] GroupLifecycleState State,
    [property: JsonIgnore] long Revision,
    [property: JsonIgnore] DateTimeOffset? ArchivedAtUtc = null,
    [property: JsonIgnore] DateTimeOffset? RecoveryExpiresAtUtc = null,
    [property: JsonIgnore] DateTimeOffset? DeletedAtUtc = null)
{
    public override string ToString() => "GroupLifecycleSnapshot [private]";
}

// Only a trusted transaction-held authority may supply this evidence. It must check
// module applicability and all operation-specific policy, ownership, current account/
// module/moderation, entitlement and capacity rules. There is no default grant or DI.
public sealed record GroupLifecycleAuthorization(
    [property: JsonIgnore] GroupLifecycleScope Group,
    [property: JsonIgnore] GroupLifecycleOperation Operation,
    [property: JsonIgnore] long GroupRevision,
    [property: JsonIgnore] Guid EvidenceId,
    [property: JsonIgnore] GroupLifecycleAuthorityStatus Status,
    [property: JsonIgnore] bool RetentionHoldsCleared = false,
    [property: JsonIgnore] Guid? CleanupReceiptId = null)
{
    public override string ToString() => "GroupLifecycleAuthorization [private]";
}

public sealed record GroupLifecycleDecision(
    [property: JsonIgnore] GroupLifecycleOutcome Outcome,
    [property: JsonIgnore] GroupLifecycleSnapshot? Next = null)
{
    public override string ToString() => "GroupLifecycleDecision [private]";
}

public static class GroupLifecyclePolicy
{
    public static readonly TimeSpan RecoveryPeriod = TimeSpan.FromDays(30);

    // now is the repository's server/database time, never a client request field.
    public static GroupLifecycleDecision Decide(GroupLifecycleSnapshot current, GroupLifecycleOperation operation,
        long expectedRevision, GroupLifecycleAuthorization? authority, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(current);
        if (!Valid(current) || !Enum.IsDefined(operation) || now.Offset != TimeSpan.Zero)
            return new(GroupLifecycleOutcome.Unavailable);
        if (authority is null || authority.Status == GroupLifecycleAuthorityStatus.Unavailable)
            return new(GroupLifecycleOutcome.Unavailable);
        if (authority.Status != GroupLifecycleAuthorityStatus.Granted || authority.EvidenceId == Guid.Empty
            || authority.Group != current.Group || authority.Operation != operation)
            return new(GroupLifecycleOutcome.Denied);
        if (expectedRevision != current.Revision || authority.GroupRevision != current.Revision || current.Revision == long.MaxValue)
            return new(GroupLifecycleOutcome.Conflict);
        if (current.State == GroupLifecycleState.Deleted) return new(GroupLifecycleOutcome.NotEligible);
        if (current.ArchivedAtUtc is { } archived && now < archived) return new(GroupLifecycleOutcome.Unavailable);

        if (operation == GroupLifecycleOperation.Archive)
        {
            if (current.State != GroupLifecycleState.Active) return new(GroupLifecycleOutcome.NotEligible);
            if (now > DateTimeOffset.MaxValue - RecoveryPeriod) return new(GroupLifecycleOutcome.Unavailable);
            return new(GroupLifecycleOutcome.Applied, current with { State = GroupLifecycleState.Archived,
                Revision = current.Revision + 1, ArchivedAtUtc = now, RecoveryExpiresAtUtc = now + RecoveryPeriod });
        }
        if (current.State != GroupLifecycleState.Archived) return new(GroupLifecycleOutcome.NotEligible);
        // The handoff does not settle the exact deadline tie. Fail closed at equality;
        // no scheduler or public restoration surface is activated by this policy.
        if (now == current.RecoveryExpiresAtUtc) return new(GroupLifecycleOutcome.BoundaryPolicyPending);
        if (operation == GroupLifecycleOperation.Restore)
            return now > current.RecoveryExpiresAtUtc ? new(GroupLifecycleOutcome.Expired)
                : new(GroupLifecycleOutcome.Applied, current with { State = GroupLifecycleState.Active,
                    Revision = current.Revision + 1, ArchivedAtUtc = null, RecoveryExpiresAtUtc = null });
        if (now < current.RecoveryExpiresAtUtc || !authority.RetentionHoldsCleared
            || authority.CleanupReceiptId is not Guid receipt || receipt == Guid.Empty)
            return new(GroupLifecycleOutcome.NotEligible);
        return new(GroupLifecycleOutcome.Applied, current with { State = GroupLifecycleState.Deleted,
            Revision = current.Revision + 1, DeletedAtUtc = now });
    }

    public static bool Valid(GroupLifecycleSnapshot value)
    {
        if (value.Group?.GroupId is not Guid id || id == Guid.Empty || value.Group.Scope is null || value.Revision <= 0)
            return false;
        return value.State switch
        {
            GroupLifecycleState.Active => value.ArchivedAtUtc is null && value.RecoveryExpiresAtUtc is null && value.DeletedAtUtc is null,
            GroupLifecycleState.Archived or GroupLifecycleState.Deleted => value.ArchivedAtUtc is { Offset: var a } start
                && a == TimeSpan.Zero && start <= DateTimeOffset.MaxValue - RecoveryPeriod
                && value.RecoveryExpiresAtUtc == start + RecoveryPeriod
                && (value.State == GroupLifecycleState.Archived ? value.DeletedAtUtc is null
                    : value.DeletedAtUtc is { Offset: var d } end && d == TimeSpan.Zero && end > value.RecoveryExpiresAtUtc),
            _ => false
        };
    }
}
