using Andril.Groups.Entities;
using Andril.Groups.Lifecycle;
using Andril.Groups.Policies;
using Xunit;

namespace Andril.UnitTests.Groups;

public sealed class GroupInactivityEvaluatorTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 28, 0, 0, 0, TimeSpan.Zero);
    private static readonly GroupLifecycleScope Group = new(Guid.NewGuid(), new("hobbies", GroupKind.Club));
    private static GroupMessageActivity Activity(long count) => new(Group, Now.AddDays(-30), Now, count,
        Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), true);

    [Theory]
    [InlineData(0, GroupActivityOutcome.Inactive)]
    [InlineData(9, GroupActivityOutcome.Inactive)]
    [InlineData(10, GroupActivityOutcome.ThresholdSatisfied)]
    [InlineData(11, GroupActivityOutcome.ThresholdSatisfied)]
    [InlineData(long.MaxValue, GroupActivityOutcome.ThresholdSatisfied)]
    [InlineData(-1, GroupActivityOutcome.Unavailable)]
    public void ConfirmedThresholdDistinguishesUnknownAndZero(long count, GroupActivityOutcome expected) =>
        Assert.Equal(expected, new GroupInactivityEvaluator(new Clock()).Evaluate(Group, Activity(count)));

    [Fact]
    public void RollingWindowMustMatchExactServerTimeAndApprovedEligibility()
    {
        var source = Activity(0);
        foreach (var invalid in new[] {
            source with { WindowStartUtc = source.WindowStartUtc.AddTicks(-1) },
            source with { WindowStartUtc = source.WindowStartUtc.AddTicks(1) },
            source with { WindowEndUtc = Now.AddTicks(-1) }, source with { WindowEndUtc = Now.AddTicks(1) },
            source with { ApprovedRulesId = Guid.Empty }, source with { SourceRevision = Guid.Empty },
            source with { EligibleForEvaluation = false },
            source with { Group = new(Group.GroupId, new("social", GroupKind.Zone)) }
        }) Assert.Equal(GroupActivityOutcome.Unavailable, GroupInactivityEvaluator.EvaluateAt(Group, invalid, Now));
        Assert.Equal(GroupActivityOutcome.Unavailable, GroupInactivityEvaluator.EvaluateAt(Group, null, Now));
    }

    private sealed class Clock : TimeProvider { public override DateTimeOffset GetUtcNow() => Now; }
}
