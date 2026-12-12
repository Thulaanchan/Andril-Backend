using Andril.Economy.FlightPoints;

namespace Andril.Persistence.Repositories.Hobbies;

internal readonly record struct MapFlightPointsEventKey(
    Guid ContributionId, Guid AcceptedDecisionId, FlightPointsRewardType RewardType)
{
    internal const string Module = "Hobbies";
}

internal readonly record struct MapFlightPointsEntitlementKey(
    Guid AttractionId, Guid? HobbiesOwnerId, FlightPointsRewardType RewardType);

/// <summary>
/// Projects proposed entitlement and event keys from verified Map evidence.
/// Does not allocate a reward or replace the deployed ledger idempotency keys.
/// </summary>
internal sealed record MapFlightPointsRewardIdentity
{
    private MapFlightPointsRewardIdentity(
        MapFlightPointsEventKey eventKey, MapFlightPointsEntitlementKey entitlementKey, Guid recipientId)
    {
        EventKey = eventKey;
        EntitlementKey = entitlementKey;
        RecipientId = recipientId;
    }

    internal MapFlightPointsEventKey EventKey { get; }
    internal MapFlightPointsEntitlementKey EntitlementKey { get; }
    internal Guid RecipientId { get; }

    internal static MapFlightPointsRewardIdentity? FromApprovedSource(
        MapContributionRewardSource source, FlightPointsRewardType rewardType)
    {
        if (source.ContributionId == Guid.Empty || source.DecisionId == Guid.Empty
            || source.HobbiesProfileId == Guid.Empty || source.AttractionId == Guid.Empty
            || rewardType is not (FlightPointsRewardType.FirstEligibleContribution or FlightPointsRewardType.FirstExplorer))
        {
            return null;
        }

        Guid? entitlementOwner = rewardType == FlightPointsRewardType.FirstEligibleContribution
            ? source.HobbiesProfileId
            : null;
        return new(
            new(source.ContributionId, source.DecisionId, rewardType),
            new(source.AttractionId, entitlementOwner, rewardType),
            source.HobbiesProfileId);
    }
}
