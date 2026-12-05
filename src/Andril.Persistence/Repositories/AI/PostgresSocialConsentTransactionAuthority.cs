using Andril.AI.ChatBox;
using Andril.AI.DTOs;
using Andril.AI.Interfaces;
using Andril.AI.Policies;
using Andril.Persistence.DbContexts;
using Andril.Shared.Authentication;
using Microsoft.EntityFrameworkCore;

namespace Andril.Persistence.Repositories.AI;

/// <summary>
/// Authoritative PostgreSQL transaction verifier for Social contextual AI consent flows (`B03-T25`).
/// Checks live Social module epoch, verified JWT session_id claim, 18+ age, opt-in, active standing,
/// safety status, and active account owner state inside the consent transaction without granting
/// unapproved dispatch or external LLM access.
/// </summary>
public sealed class PostgresSocialConsentTransactionAuthority(
    ICurrentUser currentUser,
    Func<Guid?>? readSessionEpoch = null,
    ISocialConsentRuntimeEvidence? runtimeEvidence = null)
    : ISocialConsentTransactionAuthority
{
    public const string DefaultPurposeId = "social-contextual-recommendation";
    public const string DefaultPurposeVersion = "v1";
    public const string DefaultScopeId = "self";
    public const string DefaultNoticeRevision = "social-contextual-ai-notice-v1";

    private static readonly AiConsentNotice ApprovedNotice = new(
        Revision: DefaultNoticeRevision,
        RecommendationDescription: "Generate private optional suggestions for the caller's own Social conversation context.",
        CurrentConversationUseDescription: "Use only the caller's active self-scoped Social conversation while consent remains active.");

    public async Task<SocialConsentAuthorityEvidence?> ResolveAsync(
        SocialDbContext database,
        AiOperationReference operation,
        AiConsentPurpose? purpose,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(operation);
        token.ThrowIfCancellationRequested();

        // A JWT claim and Social membership are not conversation or interaction authority.
        if (!AiOperationPolicy.ValidReference(operation) || operation.Actor.Module != AiModule.Social ||
            runtimeEvidence is null || database.Database.CurrentTransaction is null ||
            !currentUser.IsAuthenticated || currentUser.UserId is not Guid subject || subject == Guid.Empty)
            return null;

        if (!TryReadSessionEpoch(out var sessionEpoch))
            return null;

        if (purpose is not null &&
            (!string.Equals(purpose.Id, DefaultPurposeId, StringComparison.Ordinal) ||
             !string.Equals(purpose.Version, DefaultPurposeVersion, StringComparison.Ordinal) ||
             !string.Equals(purpose.ScopeId, DefaultScopeId, StringComparison.Ordinal)))
        {
            return null;
        }

        var row = await database.Database.SqlQuery<ActorStateRow>($"""
            SELECT account_id AS "AccountId",
                profile_id AS "ProfileId",
                module_epoch AS "ModuleEpoch",
                is_adult AS "IsAdult",
                is_opted_in AS "IsOptedIn",
                is_active AS "IsActive",
                is_restricted AS "IsRestricted",
                is_owner_active AS "IsOwnerActive"
            FROM andril_social_ai.read_social_contextual_actor_state({subject})
            """).SingleOrDefaultAsync(token);

        if (row is null ||
            row.AccountId != operation.Actor.UserId ||
            row.ProfileId != operation.Actor.ModuleProfileId ||
            row.ModuleEpoch is not Guid moduleEpoch ||
            moduleEpoch == Guid.Empty)
        {
            return null;
        }

        var eligible = row.IsAdult && row.IsOptedIn && row.IsActive && !row.IsRestricted && row.IsOwnerActive;
        if (!eligible || !await runtimeEvidence.VerifyLiveScopeAsync(database, operation,
                sessionEpoch, moduleEpoch, token))
            return null;
        var now = await database.Database.SqlQuery<DateTimeOffset>($"""
            SELECT clock_timestamp() AS "Value"
            """).SingleAsync(token);

        var lifecycle = new AiConsentLifecycle(
            Operation: operation,
            SessionEpoch: sessionEpoch,
            ModuleEpoch: moduleEpoch,
            NowUtc: now,
            SessionActive: eligible && sessionEpoch != Guid.Empty,
            ConversationAvailable: true,
            EligibilityVerified: eligible,
            RecoveryVerified: eligible && !row.IsRestricted);

        return new SocialConsentAuthorityEvidence(lifecycle, ApprovedNotice);
    }

    public async Task<bool> VerifyNewRequestAsync(
        SocialDbContext database,
        AiConsentOfferRequest request,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(request);
        if (request.ExplicitNewUserRequestEvidenceId is not Guid evidenceId || evidenceId == Guid.Empty)
            return false;

        var evidence = await ResolveAsync(database, request.Reference.Operation, request.Reference.Purpose, token);
        return evidence is not null &&
               evidence.Lifecycle.EligibilityVerified &&
               evidence.Lifecycle.SessionActive &&
               evidence.Lifecycle.ModuleEpoch == request.Reference.ModuleEpoch &&
               evidence.Lifecycle.SessionEpoch == request.Reference.SessionEpoch &&
               runtimeEvidence is not null &&
               await runtimeEvidence.VerifyExplicitRequestAsync(database, request, token);
    }

    public async Task<bool> VerifyDecisionAsync(
        SocialDbContext database,
        AiConsentDecisionRequest request,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(request);
        if (request.DecisionEvidenceId == Guid.Empty || request.OfferRevision == Guid.Empty)
            return false;

        var evidence = await ResolveAsync(database, request.Reference.Operation, request.Reference.Purpose, token);
        return evidence is not null &&
               evidence.Lifecycle.EligibilityVerified &&
               evidence.Lifecycle.SessionActive &&
               evidence.Lifecycle.ModuleEpoch == request.Reference.ModuleEpoch &&
               evidence.Lifecycle.SessionEpoch == request.Reference.SessionEpoch &&
               runtimeEvidence is not null &&
               await runtimeEvidence.VerifyDecisionAsync(database, request, token);
    }

    public Task<bool> TryAdmitAttemptAsync(
        SocialDbContext database,
        AiConsentStartRequest request,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // Production LLM generation dispatch and quota debit authority remain fail-closed
        // (`UnavailableAiProviderDispatchBoundary`); admission cannot bypass that boundary.
        return Task.FromResult(false);
    }

    public Task<bool> FencePendingAsync(
        SocialDbContext database,
        AiConsentReference reference,
        Guid attemptId,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return runtimeEvidence is not null && database.Database.CurrentTransaction is not null &&
               reference is not null && attemptId != Guid.Empty
            ? runtimeEvidence.FencePendingAsync(database, reference, attemptId, token)
            : Task.FromResult(false);
    }

    public async Task<bool> VerifySystemEventAsync(
        SocialDbContext database,
        AiConsentSystemInvalidation evidence,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(evidence);
        if (runtimeEvidence is null || database.Database.CurrentTransaction is null ||
            evidence.EventId == Guid.Empty)
            return false;

        // System invalidation must verify the event independently of an end-user session.
        return await runtimeEvidence.VerifySystemEventAsync(database, evidence, token);
    }

    private bool TryReadSessionEpoch(out Guid sessionEpoch)
    {
        sessionEpoch = readSessionEpoch?.Invoke() ?? Guid.Empty;
        return sessionEpoch != Guid.Empty;
    }

    private sealed record ActorStateRow(
        Guid AccountId,
        Guid ProfileId,
        Guid? ModuleEpoch,
        bool IsAdult,
        bool IsOptedIn,
        bool IsActive,
        bool IsRestricted,
        bool IsOwnerActive);
}
