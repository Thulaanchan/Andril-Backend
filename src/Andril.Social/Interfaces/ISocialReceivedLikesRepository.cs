using System.Text.Json.Serialization;
using Andril.Social.Matching;

namespace Andril.Social.Interfaces;

public static class SocialReceivedLikesPolicy
{
    public const string Version = "AND-M5-LEAD-RECEIVED-LIKES-20261129-01";
    public const string SenderNotice = "Your new positive likes can be visible to their recipients when you explicitly authorize disclosure.";
}

/// <summary>Private server evidence, projected separately for the authenticated sender.
/// No account/profile identity, client timestamp or inferred acknowledgement is accepted.
/// Lifecycle/policy invalidation is authoritative; no expiry period is invented.</summary>
public sealed record SocialInterestDisclosureAcknowledgement(
    [property: JsonIgnore] Guid Id,
    [property: JsonIgnore] string PolicyVersion,
    [property: JsonIgnore] DateTime AcknowledgedAtUtc,
    [property: JsonIgnore] Guid Revision)
{
    public override string ToString() => "Social disclosure acknowledgement [private]";
}

/// <summary>Extends the existing Social relationship store, not a second relationship system.
/// Every operation requires the caller's authenticated owned active Social profile and
/// current Accounts authorization transaction. IDs below are server-resolved correlation
/// keys, never client authentication. Implementations must reject direct unbound access.
/// Equal Free/Premium access; subscription alone grants no disclosure permission.</summary>
public interface ISocialReceivedLikesRepository
{
    /// <summary>Explicitly acknowledges the exact current version with database time and
    /// immutable scoped evidence. False/missing acknowledgement or another version denies.
    /// Does not authorize disclosure of any existing or future interest by itself.</summary>
    Task<SocialInterestDisclosureAcknowledgement> AcknowledgeAsync(Guid ownerProfileId,
        string policyVersion, bool acknowledged, CancellationToken cancellationToken = default);

    /// <summary>Records a genuinely new affirmative action and exact disclosure evidence
    /// atomically with the existing reciprocal matching pipeline. Historical positive
    /// rows and idempotent legacy positives cannot be upgraded by acknowledgement/retry.
    /// Bind sender/recipient, decision revision, acknowledgement/version and current
    /// lifecycle/safety evidence. No input timestamp or negative-disclosure operation.</summary>
    Task<SocialInterestTransactionResult> RecordDisclosablePositiveInterestAsync(
        SocialProfilePairKey pair, Guid actorProfileId, Guid acknowledgementId,
        string policyVersion, CancellationToken cancellationToken = default);

    /// <summary>Bounded newest-first incoming positive projection for the owned recipient.
    /// Reuse canonical current eligibility, active opt-in, bidirectional safety, prior-pass
    /// and active mutual-match exclusions. Unknown historical pass/disclosure evidence
    /// fails closed. Never expose exclusion reasons, raw evidence, negative/historical
    /// confidential interests or cross-module data. Revalidate under revocation fences
    /// through response materialization; no implicit match/chat/call authority.
    /// Use existing page-size/anchor/entry contracts; return at most pageSize+1 entries.</summary>
    Task<IReadOnlyList<SocialRelationshipListEntry>> ListReceivedLikesAsync(Guid ownerProfileId,
        SocialRelationshipListAnchor? before, int pageSize, CancellationToken cancellationToken = default);
}
