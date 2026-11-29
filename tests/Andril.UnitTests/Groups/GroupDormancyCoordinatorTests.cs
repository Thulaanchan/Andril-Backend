using System;
using Andril.Groups.Entities;
using Andril.Groups.Lifecycle;
using Andril.Groups.Policies;
using Xunit;

namespace Andril.UnitTests.Groups;

public sealed class GroupDormancyCoordinatorTests
{
    private sealed class TestClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset CurrentTime { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => CurrentTime;
    }

    private static GroupLifecycleSnapshot CreateSnapshot(
        GroupLifecycleState state,
        DateTimeOffset? archivedAt = null,
        DateTimeOffset? recoveryExpiresAt = null)
    {
        var scope = new GroupLifecycleScope(Guid.NewGuid(), new GroupModuleScope("social", GroupKind.Zone));
        return new GroupLifecycleSnapshot(scope, state, 1, archivedAt, recoveryExpiresAt);
    }

    [Fact]
    public void Evaluate_ActiveGroupWithSufficientMessages_ReturnsNone()
    {
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var coordinator = new GroupDormancyCoordinator(clock);
        var snapshot = CreateSnapshot(GroupLifecycleState.Active);

        var result = coordinator.Evaluate(snapshot, qualifyingMessageCount: 10);

        Assert.Equal(GroupDormancyAction.None, result.Action);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    [InlineData(9)]
    public void Evaluate_ActiveGroupWithFewerThanTenMessages_ReturnsArchiveWith30DayRecovery(int messageCount)
    {
        var now = new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);
        var clock = new TestClock(now);

        var coordinator = new GroupDormancyCoordinator(clock);
        var snapshot = CreateSnapshot(GroupLifecycleState.Active);

        var result = coordinator.Evaluate(snapshot, qualifyingMessageCount: messageCount);

        Assert.Equal(GroupDormancyAction.Archive, result.Action);
        Assert.NotNull(result.RecoveryExpiresAtUtc);
        Assert.Equal(now.AddDays(30), result.RecoveryExpiresAtUtc.Value);
    }

    [Fact]
    public void Evaluate_ArchivedGroupWithinRecoveryPeriod_ReturnsNone()
    {
        var now = new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);
        var clock = new TestClock(now);

        var archivedAt = now.AddDays(-15);
        var recoveryExpiresAt = archivedAt.AddDays(30); // 15 days in the future
        var coordinator = new GroupDormancyCoordinator(clock);
        var snapshot = CreateSnapshot(GroupLifecycleState.Archived, archivedAt, recoveryExpiresAt);

        var result = coordinator.Evaluate(snapshot, qualifyingMessageCount: 0);

        Assert.Equal(GroupDormancyAction.None, result.Action);
    }

    [Fact]
    public void Evaluate_ArchivedGroupPastRecoveryPeriodWithoutHold_ReturnsPermanentlyDelete()
    {
        var now = new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);
        var clock = new TestClock(now);

        var archivedAt = now.AddDays(-31);
        var recoveryExpiresAt = archivedAt.AddDays(30); // 1 day in the past
        var coordinator = new GroupDormancyCoordinator(clock);
        var snapshot = CreateSnapshot(GroupLifecycleState.Archived, archivedAt, recoveryExpiresAt);

        var result = coordinator.Evaluate(snapshot, qualifyingMessageCount: 0, hasAuthorizedHold: false);

        Assert.Equal(GroupDormancyAction.PermanentlyDelete, result.Action);
    }

    [Fact]
    public void Evaluate_ArchivedGroupPastRecoveryPeriodWithAuthorizedHold_BlocksDeletion()
    {
        var now = new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);
        var clock = new TestClock(now);

        var archivedAt = now.AddDays(-31);
        var recoveryExpiresAt = archivedAt.AddDays(30); // 1 day in the past
        var coordinator = new GroupDormancyCoordinator(clock);
        var snapshot = CreateSnapshot(GroupLifecycleState.Archived, archivedAt, recoveryExpiresAt);

        var result = coordinator.Evaluate(snapshot, qualifyingMessageCount: 0, hasAuthorizedHold: true);

        Assert.Equal(GroupDormancyAction.None, result.Action);
        Assert.Contains("compliance/legal hold", result.Reason);
    }
}
