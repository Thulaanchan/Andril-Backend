namespace Andril.Groups.Lifecycle;

public enum GroupActivityOutcome { Unavailable = 0, Inactive = 1, ThresholdSatisfied = 2 }

public sealed class GroupInactivityEvaluator(TimeProvider clock)
{
    public static readonly TimeSpan MeasurementWindow = TimeSpan.FromDays(30);
    public const int MinimumQualifyingMessages = 10;

    public GroupActivityOutcome Evaluate(GroupLifecycleScope group, GroupMessageActivity? evidence) =>
        EvaluateAt(group, evidence, clock.GetUtcNow());

    // Persistence calls this with database time read after acquiring the shared fence.
    public static GroupActivityOutcome EvaluateAt(GroupLifecycleScope group, GroupMessageActivity? evidence, DateTimeOffset now)
    {
        if (group?.GroupId is not Guid id || id == Guid.Empty || group.Scope is null || evidence is null
            || evidence.Group != group || !evidence.EligibleForEvaluation || evidence.EvidenceId == Guid.Empty
            || evidence.SourceRevision == Guid.Empty || evidence.ApprovedRulesId == Guid.Empty
            || evidence.QualifyingMessageCount < 0 || now.Offset != TimeSpan.Zero
            || now < DateTimeOffset.MinValue + MeasurementWindow || evidence.WindowEndUtc != now
            || evidence.WindowStartUtc.Offset != TimeSpan.Zero || evidence.WindowEndUtc.Offset != TimeSpan.Zero
            || evidence.WindowStartUtc != now - MeasurementWindow)
            return GroupActivityOutcome.Unavailable;
        return evidence.QualifyingMessageCount < MinimumQualifyingMessages
            ? GroupActivityOutcome.Inactive : GroupActivityOutcome.ThresholdSatisfied;
    }
}
