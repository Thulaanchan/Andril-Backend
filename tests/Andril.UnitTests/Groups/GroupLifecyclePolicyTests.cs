using System.Text.Json;
using Andril.Groups.Entities;
using Andril.Groups.Lifecycle;
using Andril.Groups.Policies;
using Xunit;

namespace Andril.UnitTests.Groups;

public sealed class GroupLifecyclePolicyTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 28, 0, 0, 0, TimeSpan.Zero);
    private static GroupLifecycleSnapshot Active() => new(new(Guid.NewGuid(), new("hobbies", GroupKind.Club)), GroupLifecycleState.Active, 1);
    private static GroupLifecycleAuthorization Allow(GroupLifecycleSnapshot state, GroupLifecycleOperation op) =>
        new(state.Group, op, state.Revision, Guid.NewGuid(), GroupLifecycleAuthorityStatus.Granted);

    [Fact]
    public void ArchivalPreservesScopedIdentityAndSetsOneThirtyDayRecoveryWindow()
    {
        var active = Active();
        var result = GroupLifecyclePolicy.Decide(active, GroupLifecycleOperation.Archive, 1, Allow(active, GroupLifecycleOperation.Archive), Now);
        Assert.Equal(GroupLifecycleOutcome.Applied, result.Outcome);
        Assert.Equal(active.Group, result.Next!.Group);
        Assert.Equal(Now, result.Next.ArchivedAtUtc);
        Assert.Equal(Now.AddDays(30), result.Next.RecoveryExpiresAtUtc);
        Assert.Equal(2, result.Next.Revision);
        Assert.True(GroupLifecyclePolicy.Valid(result.Next));
        Assert.Equal(GroupLifecycleOutcome.NotEligible, GroupLifecyclePolicy.Decide(result.Next,
            GroupLifecycleOperation.Archive, 2, Allow(result.Next, GroupLifecycleOperation.Archive), Now.AddMinutes(1)).Outcome);
    }

    [Fact]
    public void UnavailableDeniedForeignScopeAndStaleRevisionNeverTransition()
    {
        var active = Active();
        var allow = Allow(active, GroupLifecycleOperation.Archive);
        Assert.Equal(GroupLifecycleOutcome.Unavailable, GroupLifecyclePolicy.Decide(active, allow.Operation, 1, null, Now).Outcome);
        Assert.Equal(GroupLifecycleOutcome.Denied, GroupLifecyclePolicy.Decide(active, allow.Operation, 1,
            allow with { Status = GroupLifecycleAuthorityStatus.Denied }, Now).Outcome);
        Assert.Equal(GroupLifecycleOutcome.Denied, GroupLifecyclePolicy.Decide(active, allow.Operation, 1,
            allow with { Group = new(active.Group.GroupId, new("social", GroupKind.Zone)) }, Now).Outcome);
        Assert.Equal(GroupLifecycleOutcome.Conflict, GroupLifecyclePolicy.Decide(active, allow.Operation, 2, allow, Now).Outcome);
    }

    [Fact]
    public void RestorationRequiresCurrentGrantAndDoesNotExtendRecovery()
    {
        var active = Active();
        var archived = GroupLifecyclePolicy.Decide(active, GroupLifecycleOperation.Archive, 1, Allow(active, GroupLifecycleOperation.Archive), Now).Next!;
        var grant = Allow(archived, GroupLifecycleOperation.Restore);
        Assert.Equal(GroupLifecycleOutcome.Applied, GroupLifecyclePolicy.Decide(archived, grant.Operation, 2, grant, Now.AddDays(29)).Outcome);
        Assert.Equal(GroupLifecycleOutcome.Expired, GroupLifecyclePolicy.Decide(archived, grant.Operation, 2, grant, Now.AddDays(31)).Outcome);
        Assert.Equal(GroupLifecycleOutcome.BoundaryPolicyPending, GroupLifecyclePolicy.Decide(archived, grant.Operation, 2, grant, Now.AddDays(30)).Outcome);
    }

    [Fact]
    public void DeletionRequiresExpiredRecoveryClearedHoldsAndCompletedCleanupAndIsTerminal()
    {
        var active = Active();
        var archived = GroupLifecyclePolicy.Decide(active, GroupLifecycleOperation.Archive, 1, Allow(active, GroupLifecycleOperation.Archive), Now).Next!;
        var grant = Allow(archived, GroupLifecycleOperation.CompleteDeletion);
        Assert.Equal(GroupLifecycleOutcome.NotEligible, GroupLifecyclePolicy.Decide(archived, grant.Operation, 2, grant, Now.AddDays(31)).Outcome);
        grant = grant with { RetentionHoldsCleared = true, CleanupReceiptId = Guid.NewGuid() };
        Assert.Equal(GroupLifecycleOutcome.NotEligible, GroupLifecyclePolicy.Decide(archived, grant.Operation, 2, grant, Now.AddDays(29)).Outcome);
        var terminal = GroupLifecyclePolicy.Decide(archived, grant.Operation, 2, grant, Now.AddDays(31)).Next!;
        Assert.True(GroupLifecyclePolicy.Valid(terminal));
        Assert.Equal(GroupLifecycleOutcome.NotEligible, GroupLifecyclePolicy.Decide(terminal, GroupLifecycleOperation.Restore,
            terminal.Revision, Allow(terminal, GroupLifecycleOperation.Restore), Now.AddDays(31)).Outcome);
    }

    [Fact]
    public void InvalidClockAndSnapshotFailClosedAndDiagnosticsConcealScope()
    {
        var active = Active();
        Assert.False(GroupLifecyclePolicy.Valid(active with { Revision = 0 }));
        Assert.False(GroupLifecyclePolicy.Valid(active with { ArchivedAtUtc = Now }));
        Assert.Equal(GroupLifecycleOutcome.Unavailable, GroupLifecyclePolicy.Decide(active, GroupLifecycleOperation.Archive, 1,
            Allow(active, GroupLifecycleOperation.Archive), Now.ToOffset(TimeSpan.FromHours(1))).Outcome);
        Assert.Equal("{}", JsonSerializer.Serialize(active));
        Assert.DoesNotContain(active.Group.GroupId.ToString(), active.ToString());
    }
}
