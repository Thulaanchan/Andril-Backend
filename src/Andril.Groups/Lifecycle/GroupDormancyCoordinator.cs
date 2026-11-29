using System;
using Andril.Groups.Entities;

namespace Andril.Groups.Lifecycle;

public enum GroupDormancyAction
{
    None = 0,
    Archive = 1,
    PermanentlyDelete = 2
}

public sealed record GroupDormancyEvaluationResult(
    GroupDormancyAction Action,
    string Reason,
    DateTimeOffset? RecoveryExpiresAtUtc = null
);

/// <summary>
/// Domain coordinator enforcing the exact approved Group lifecycle state machine:
/// 1. Inactivity trigger: fewer than 10 qualifying messages within rolling 30-day window.
/// 2. Automatic recoverable archival: transitions to Archived state.
/// 3. 30-day recovery period: group remains recoverable for 30 days after archival.
/// 4. Permanent deletion: executes only after the 30-day recovery window expires,
///    subject to authorized legal/compliance holds and cleanup contracts.
/// </summary>
public sealed class GroupDormancyCoordinator
{
    public static readonly TimeSpan RollingWindow = GroupInactivityEvaluator.MeasurementWindow; // 30 days
    public const int MessageThreshold = GroupInactivityEvaluator.MinimumQualifyingMessages;    // 10 messages
    public static readonly TimeSpan RecoveryPeriod = GroupLifecyclePolicy.RecoveryPeriod;        // 30 days

    private readonly TimeProvider _clock;

    public GroupDormancyCoordinator(TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>
    /// Evaluates whether an active or archived group requires a lifecycle state transition.
    /// </summary>
    /// <param name="snapshot">The current lifecycle snapshot of the group.</param>
    /// <param name="qualifyingMessageCount">Number of qualifying messages in rolling 30 days.</param>
    /// <param name="hasAuthorizedHold">Whether an active legal, compliance, or moderation hold exists. Defaults to null (unknown/fail-closed).</param>
    /// <param name="hasCleanupAcceptance">Whether authoritative cleanup acceptance/receipts exist.</param>
    /// <returns>The evaluated dormancy action.</returns>
    public GroupDormancyEvaluationResult Evaluate(
        GroupLifecycleSnapshot snapshot,
        int qualifyingMessageCount,
        bool? hasAuthorizedHold = null,
        bool? hasCleanupAcceptance = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var now = _clock.GetUtcNow();

        switch (snapshot.State)
        {
            case GroupLifecycleState.Active:
                if (qualifyingMessageCount < MessageThreshold)
                {
                    var recoveryExpires = now.Add(RecoveryPeriod);
                    return new GroupDormancyEvaluationResult(
                        GroupDormancyAction.Archive,
                        $"Qualifying messages in rolling 30 days ({qualifyingMessageCount}) is below approved threshold ({MessageThreshold}).",
                        recoveryExpires);
                }
                return new GroupDormancyEvaluationResult(GroupDormancyAction.None, "Active and satisfies message activity threshold.");

            case GroupLifecycleState.Archived:
                // Hardening: missing or contradictory timestamps must fail closed and never authorize deletion
                if (!snapshot.RecoveryExpiresAtUtc.HasValue && !snapshot.ArchivedAtUtc.HasValue)
                {
                    return new GroupDormancyEvaluationResult(
                        GroupDormancyAction.None,
                        "Missing lifecycle timestamps for archived group; fail-closed.");
                }

                if (snapshot.RecoveryExpiresAtUtc.HasValue && snapshot.ArchivedAtUtc.HasValue &&
                    snapshot.RecoveryExpiresAtUtc.Value < snapshot.ArchivedAtUtc.Value)
                {
                    return new GroupDormancyEvaluationResult(
                        GroupDormancyAction.None,
                        "Contradictory lifecycle timestamps (recovery expires before archival); fail-closed.");
                }

                var recoveryExpiry = snapshot.RecoveryExpiresAtUtc
                    ?? snapshot.ArchivedAtUtc!.Value.Add(RecoveryPeriod);

                if (now >= recoveryExpiry)
                {
                    // Fail-closed hold evaluation: unknown or active holds prohibit deletion
                    if (!hasAuthorizedHold.HasValue)
                    {
                        return new GroupDormancyEvaluationResult(
                            GroupDormancyAction.None,
                            "Recovery period expired but compliance/legal hold status is unknown or unverified; fail-closed.",
                            recoveryExpiry);
                    }

                    if (hasAuthorizedHold.Value)
                    {
                        return new GroupDormancyEvaluationResult(
                            GroupDormancyAction.None,
                            "Recovery period expired but permanent deletion is blocked by authorized compliance/legal hold.",
                            recoveryExpiry);
                    }

                    if (hasCleanupAcceptance == false)
                    {
                        return new GroupDormancyEvaluationResult(
                            GroupDormancyAction.None,
                            "Permanent deletion blocked by missing authoritative cleanup acceptance.",
                            recoveryExpiry);
                    }

                    return new GroupDormancyEvaluationResult(
                        GroupDormancyAction.PermanentlyDelete,
                        "30-day recovery window has expired and all compliance holds are clear.",
                        recoveryExpiry);
                }

                return new GroupDormancyEvaluationResult(
                    GroupDormancyAction.None,
                    $"Group is in recoverable archive until {recoveryExpiry:O}.",
                    recoveryExpiry);

            case GroupLifecycleState.Deleted:
            default:
                return new GroupDormancyEvaluationResult(GroupDormancyAction.None, "Terminal or unmanaged state.");
        }
    }
}
