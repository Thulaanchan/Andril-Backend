using Andril.AI.ChatBox;
using Andril.AI.DTOs;
using Andril.AI.Interfaces;
using Andril.AI.Policies;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.AI;
using Microsoft.EntityFrameworkCore;

namespace Andril.API.Authorization.Social;

// These are internal observations, never HTTP DTOs or client credentials.
// The source must independently resolve server-owned records and hold the
// applicable ownership, interaction and lifecycle fences on the supplied transaction.
// No default source, storage schema, retention rule or participant-message access is defined here.
internal interface ISocialConsentEvidenceSource
{
    Task<SocialConsentScopeObservation?> ReadScopeAsync(SocialDbContext database,
        AiConsentReference reference, CancellationToken token);
    Task<SocialConsentInteractionObservation?> ReadInteractionAsync(SocialDbContext database,
        Guid evidenceId, CancellationToken token);
    Task<SocialConsentPendingFenceObservation?> FencePendingAsync(SocialDbContext database,
        AiConsentReference reference, Guid attemptId, CancellationToken token);
    // The source must authenticate an authorized SYSTEM caller independently of any user JWT.
    Task<AiConsentSystemInvalidation?> ReadVerifiedSystemEventAsync(SocialDbContext database,
        Guid eventId, CancellationToken token);
}

internal sealed record SocialConsentScopeObservation(AiConsentReference Reference,
    bool SelfOwned, bool Selected, bool Available, bool RecoveryVerified);

internal enum SocialConsentInteractionKind { Unknown, ExplicitRequest, Allow, NotNow }

internal sealed record SocialConsentInteractionObservation(Guid EvidenceId,
    AiConsentReference Reference, Guid RequestId, SocialConsentInteractionKind Kind,
    string NoticeRevision, Guid? OfferRevision);

internal sealed record SocialConsentPendingFenceObservation(AiConsentReference Reference,
    Guid AttemptId, bool DurablyFenced);

/// <summary>Composes the existing provider/local session authority with exact server evidence
/// observations. Does not issue evidence, authorize dispatch, or claim a missing source exists.</summary>
internal sealed class SocialConsentRuntimeEvidenceAdapter(
    SocialContextualSessionAuthority sessions, ISocialConsentEvidenceSource source) : ISocialConsentRuntimeEvidence
{
    public async Task<bool> VerifyLiveScopeAsync(SocialDbContext database, AiOperationReference operation,
        Guid sessionEpoch, Guid moduleEpoch, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var tx = database.Database.CurrentTransaction;
        if (tx is null || !AiOperationPolicy.ValidReference(operation) ||
            operation.Actor.Module != AiModule.Social || sessionEpoch == Guid.Empty || moduleEpoch == Guid.Empty)
            return false;
        var reference = new AiConsentReference(operation, Purpose(), sessionEpoch, moduleEpoch);
        if (!await sessions.VerifyAsync(database, operation.Actor.UserId, sessionEpoch, token))
            return false;
        var observed = await source.ReadScopeAsync(database, reference, token);
        token.ThrowIfCancellationRequested();
        return ReferenceEquals(tx, database.Database.CurrentTransaction) && MatchesScope(reference, observed);
    }

    public async Task<bool> VerifyExplicitRequestAsync(SocialDbContext database,
        AiConsentOfferRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var tx = database.Database.CurrentTransaction;
        if (tx is null || !Valid(request.Reference) || request.RequestId == Guid.Empty ||
            request.ExplicitNewUserRequestEvidenceId is not Guid evidenceId || evidenceId == Guid.Empty)
            return false;
        var observed = await source.ReadInteractionAsync(database, evidenceId, token);
        token.ThrowIfCancellationRequested();
        return ReferenceEquals(tx, database.Database.CurrentTransaction) &&
            MatchesInteraction(request, observed);
    }

    public async Task<bool> VerifyDecisionAsync(SocialDbContext database,
        AiConsentDecisionRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var tx = database.Database.CurrentTransaction;
        if (tx is null || !Valid(request.Reference) || request.RequestId == Guid.Empty ||
            request.DecisionEvidenceId == Guid.Empty || request.OfferRevision == Guid.Empty ||
            !AiContextualConsentPolicy.ValidDecision(request.Decision))
            return false;
        var observed = await source.ReadInteractionAsync(database, request.DecisionEvidenceId, token);
        token.ThrowIfCancellationRequested();
        return ReferenceEquals(tx, database.Database.CurrentTransaction) &&
            MatchesInteraction(request, observed);
    }

    public async Task<bool> FencePendingAsync(SocialDbContext database, AiConsentReference reference,
        Guid attemptId, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var tx = database.Database.CurrentTransaction;
        if (tx is null || !Valid(reference) || attemptId == Guid.Empty) return false;
        var observed = await source.FencePendingAsync(database, reference, attemptId, token);
        token.ThrowIfCancellationRequested();
        return ReferenceEquals(tx, database.Database.CurrentTransaction) &&
            observed is { DurablyFenced: true } && observed.Reference == reference && observed.AttemptId == attemptId;
    }

    public async Task<bool> VerifySystemEventAsync(SocialDbContext database,
        AiConsentSystemInvalidation evidence, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var tx = database.Database.CurrentTransaction;
        if (tx is null || !Valid(evidence.Reference) || evidence.EventId == Guid.Empty ||
            !Enum.IsDefined(evidence.Reason) || evidence.Reason == AiConsentRevocationReason.Unknown)
            return false;
        var observed = await source.ReadVerifiedSystemEventAsync(database, evidence.EventId, token);
        token.ThrowIfCancellationRequested();
        return ReferenceEquals(tx, database.Database.CurrentTransaction) && observed == evidence;
    }

    internal static bool MatchesScope(AiConsentReference reference, SocialConsentScopeObservation? observed) =>
        Valid(reference) && observed is { SelfOwned: true, Selected: true, Available: true, RecoveryVerified: true } &&
        observed.Reference == reference;

    internal static bool MatchesInteraction(AiConsentRequest request, SocialConsentInteractionObservation? observed)
    {
        if (!Valid(request.Reference) || request.RequestId == Guid.Empty || observed is null ||
            observed.Reference != request.Reference || observed.RequestId != request.RequestId ||
            observed.EvidenceId == Guid.Empty ||
            !string.Equals(observed.NoticeRevision, PostgresSocialConsentTransactionAuthority.DefaultNoticeRevision, StringComparison.Ordinal))
            return false;
        return request switch
        {
            AiConsentOfferRequest offer => offer.ExplicitNewUserRequestEvidenceId == observed.EvidenceId &&
                observed.Kind == SocialConsentInteractionKind.ExplicitRequest && observed.OfferRevision is null,
            AiConsentDecisionRequest decision => decision.DecisionEvidenceId == observed.EvidenceId &&
                decision.OfferRevision != Guid.Empty && decision.OfferRevision == observed.OfferRevision &&
                (decision.Decision switch
                {
                    AiConsentDecision.Allow => observed.Kind == SocialConsentInteractionKind.Allow,
                    AiConsentDecision.NotNow => observed.Kind == SocialConsentInteractionKind.NotNow,
                    _ => false
                }),
            _ => false
        };
    }

    private static bool Valid(AiConsentReference reference) =>
        AiContextualConsentPolicy.ValidReference(reference) && reference.Operation.Actor.Module == AiModule.Social &&
        reference.Purpose == Purpose();

    private static AiConsentPurpose Purpose() => new(
        PostgresSocialConsentTransactionAuthority.DefaultPurposeId,
        PostgresSocialConsentTransactionAuthority.DefaultPurposeVersion,
        PostgresSocialConsentTransactionAuthority.DefaultScopeId);
}
