using Andril.AI.ChatBox;
using Andril.AI.DTOs;
using Andril.AI.Interfaces;
using Andril.AI.Policies;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.AI;
using Andril.Shared.Authentication;
using Microsoft.EntityFrameworkCore;

namespace Andril.API.Authorization.Social;

/// <summary>
/// M5-owned metadata-only PostgreSQL ownership source for a private Social contextual
/// conversation. Reuses M1's exact actor/module ownership principle and M2's verified
/// session fence. Never reads Learning AI or participant messages. No OpenAI dispatch.
/// Not registered by default; the authenticated action handler and deployment/cleanup contract
/// must be completed before user-facing activation.
/// </summary>
internal sealed class PostgresSocialContextualConversationOwnership(
    ICurrentUser currentUser, SocialContextualSessionAuthority sessions) : ISocialConsentEvidenceSource
{
    private static AiConsentPurpose Purpose => new(
        PostgresSocialConsentTransactionAuthority.DefaultPurposeId,
        PostgresSocialConsentTransactionAuthority.DefaultPurposeVersion,
        PostgresSocialConsentTransactionAuthority.DefaultScopeId);

    // Called only by an authenticated, intentional new-context handler. The request ID is
    // an idempotency selector, never a conversation ID or proof of consent. Both IDs are
    // minted in PostgreSQL. An existing selection is not silently replaced.
    internal async Task<AiConsentReference?> CreateAsync(SocialDbContext db, AiAuthorizedActor actor,
        Guid sessionId, Guid requestId, CancellationToken token = default)
    {
        if (requestId == Guid.Empty) return null;
        var binding = await ResolveAsync(db, actor, sessionId, token);
        if (binding is null) return null;
        var row = await db.Database.SqlQuery<ScopeIds>($"""
            SELECT conversation_id AS "ConversationId", operation_id AS "OperationId"
            FROM andril_social_ai.create_self_context({binding.Subject}, {actor.UserId},
                {actor.ModuleProfileId}, {sessionId}, {binding.ModuleEpoch}, {requestId})
            """).SingleOrDefaultAsync(token);
        if (row is null || row.ConversationId == Guid.Empty || row.OperationId == Guid.Empty) return null;
        return new(new AiOperationReference(actor, row.ConversationId, row.OperationId),
            Purpose, sessionId, binding.ModuleEpoch);
    }

    // Selectors alone never grant access. Resolve current server epochs; the
    // caller must still prove selection/interaction through the database functions.
    internal async Task<AiConsentReference?> ResolveReferenceAsync(SocialDbContext db,
        AiAuthorizedActor actor, Guid sessionId, Guid conversationId, Guid operationId, CancellationToken token)
    {
        if (conversationId == Guid.Empty || operationId == Guid.Empty) return null;
        var binding = await ResolveAsync(db, actor, sessionId, token);
        return binding is null ? null : new(new AiOperationReference(actor, conversationId, operationId),
            Purpose, sessionId, binding.ModuleEpoch);
    }

    internal async Task<AiConsentReference?> ReadSelectedAsync(SocialDbContext db, AiAuthorizedActor actor,
        Guid sessionId, CancellationToken token)
    {
        var binding = await ResolveAsync(db, actor, sessionId, token);
        if (binding is null) return null;
        var row = await db.Database.SqlQuery<ScopeIds>($"""
            SELECT conversation_id AS "ConversationId", operation_id AS "OperationId"
            FROM andril_social_ai.read_selected_self_context({binding.Subject}, {actor.UserId},
                {actor.ModuleProfileId}, {sessionId}, {binding.ModuleEpoch})
            """).SingleOrDefaultAsync(token);
        if (row is null || row.ConversationId == Guid.Empty || row.OperationId == Guid.Empty) return null;
        return new(new AiOperationReference(actor,row.ConversationId,row.OperationId),
            Purpose,sessionId,binding.ModuleEpoch);
    }

    internal async Task<(AiConsentReference Reference, Guid RequestId, Guid EvidenceId)?> ReadInterruptedAsync(
        SocialDbContext db, AiAuthorizedActor actor, Guid sessionId, CancellationToken token)
    {
        var binding = await ResolveAsync(db, actor, sessionId, token);
        if (binding is null) return null;
        var row = await db.Database.SqlQuery<InterruptedIds>($"""
            SELECT conversation_id AS "ConversationId", operation_id AS "OperationId",
                request_id AS "RequestId", evidence_id AS "EvidenceId"
            FROM andril_social_ai.read_interrupted_self_context({binding.Subject}, {actor.UserId},
                {actor.ModuleProfileId}, {sessionId}, {binding.ModuleEpoch})
            """).SingleOrDefaultAsync(token);
        if (row is null || row.ConversationId == Guid.Empty || row.OperationId == Guid.Empty ||
            row.RequestId == Guid.Empty || row.EvidenceId == Guid.Empty) return null;
        return (new AiConsentReference(new AiOperationReference(actor,row.ConversationId,row.OperationId),
            Purpose,sessionId,binding.ModuleEpoch),row.RequestId,row.EvidenceId);
    }

    public async Task<SocialConsentScopeObservation?> ReadScopeAsync(SocialDbContext db,
        AiConsentReference reference, CancellationToken token)
    {
        if (!Valid(reference)) return null;
        var actor = reference.Operation.Actor;
        var binding = await ResolveAsync(db, actor, reference.SessionEpoch, token);
        if (binding is null || binding.ModuleEpoch != reference.ModuleEpoch) return null;
        var owned = await db.Database.SqlQuery<bool>($"""
            SELECT andril_social_ai.read_self_context({binding.Subject}, {actor.UserId},
                {actor.ModuleProfileId}, {reference.SessionEpoch}, {reference.ModuleEpoch},
                {reference.Operation.ConversationId}, {reference.Operation.OperationId}) AS "Value"
            """).SingleAsync(token);
        return owned ? new(reference, SelfOwned: true, Selected: true, Available: true, RecoveryVerified: true) : null;
    }

    // Explicit close revokes selection immediately. A live consent must be withdrawn
    // via the canonical consent transaction first; never abandon an in-flight attempt.
    internal async Task<bool> CloseAsync(SocialDbContext db, AiConsentReference reference,
        CancellationToken token = default)
    {
        if (!Valid(reference)) return false;
        var actor = reference.Operation.Actor;
        var binding = await ResolveAsync(db, actor, reference.SessionEpoch, token);
        if (binding is null || binding.ModuleEpoch != reference.ModuleEpoch) return false;
        return await db.Database.SqlQuery<bool>($"""
            SELECT andril_social_ai.close_self_context({binding.Subject}, {actor.UserId},
                {actor.ModuleProfileId}, {reference.SessionEpoch}, {reference.ModuleEpoch},
                {reference.Operation.ConversationId}, {reference.Operation.OperationId}) AS "Value"
            """).SingleAsync(token);
    }

    // Called by an authenticated explicit action handler only. The server chooses
    // evidence ID and current approved notice; the request ID is an idempotency key.
    internal async Task<Guid?> RecordInteractionAsync(SocialDbContext db, AiConsentReference reference,
        Guid requestId, SocialConsentInteractionKind kind, Guid? offerRevision, CancellationToken token = default)
    {
        if (!Valid(reference) || requestId == Guid.Empty ||
            kind is not (SocialConsentInteractionKind.ExplicitRequest or SocialConsentInteractionKind.Allow or SocialConsentInteractionKind.NotNow) ||
            (kind == SocialConsentInteractionKind.ExplicitRequest ? offerRevision is not null :
                offerRevision is null || offerRevision == Guid.Empty))
            return null;
        var actor = reference.Operation.Actor;
        var binding = await ResolveAsync(db, actor, reference.SessionEpoch, token);
        if (binding is null || binding.ModuleEpoch != reference.ModuleEpoch) return null;
        return await db.Database.SqlQuery<Guid?>($"""
            SELECT andril_social_ai.record_self_interaction({binding.Subject}, {actor.UserId},
                {actor.ModuleProfileId}, {reference.SessionEpoch}, {reference.ModuleEpoch},
                {reference.Operation.ConversationId}, {reference.Operation.OperationId}, {requestId},
                {(int)kind}, {PostgresSocialConsentTransactionAuthority.DefaultNoticeRevision}, {offerRevision}) AS "Value"
            """).SingleAsync(token);
    }

    internal async Task<(AiConsentReference Reference, Guid EvidenceId)?> ContinueAsync(SocialDbContext db,
        AiConsentReference previous, Guid explicitRequestId, CancellationToken token = default)
    {
        if (!Valid(previous) || explicitRequestId == Guid.Empty) return null;
        var actor = previous.Operation.Actor;
        var binding = await ResolveAsync(db, actor, previous.SessionEpoch, token);
        if (binding is null || binding.ModuleEpoch != previous.ModuleEpoch) return null;
        var row = await db.Database.SqlQuery<ContinuationIds>($"""
            SELECT operation_id AS "OperationId", evidence_id AS "EvidenceId"
            FROM andril_social_ai.continue_self_context({binding.Subject}, {actor.UserId}, {actor.ModuleProfileId},
                {previous.SessionEpoch}, {previous.ModuleEpoch}, {previous.Operation.ConversationId},
                {previous.Operation.OperationId}, {explicitRequestId})
            """).SingleOrDefaultAsync(token);
        if (row is null || row.OperationId == Guid.Empty || row.EvidenceId == Guid.Empty ||
            row.OperationId == previous.Operation.OperationId) return null;
        return (previous with { Operation = previous.Operation with { OperationId = row.OperationId } }, row.EvidenceId);
    }

    public async Task<SocialConsentInteractionObservation?> ReadInteractionAsync(SocialDbContext db,
        Guid evidenceId, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var tx = db.Database.CurrentTransaction;
        if (tx is null || evidenceId == Guid.Empty || !currentUser.IsAuthenticated ||
            currentUser.UserId is not Guid subject || subject == Guid.Empty) return null;
        var row = await db.Database.SqlQuery<InteractionRow>($"""
            SELECT evidence_id AS "EvidenceId", account_id AS "AccountId", profile_id AS "ProfileId",
                conversation_id AS "ConversationId", operation_id AS "OperationId", session_epoch AS "SessionEpoch",
                module_epoch AS "ModuleEpoch", request_id AS "RequestId", kind AS "Kind",
                notice_revision AS "NoticeRevision", offer_revision AS "OfferRevision"
            FROM andril_social_ai.read_self_interaction({subject}, {evidenceId})
            """).SingleOrDefaultAsync(token);
        if (row is null || row.EvidenceId != evidenceId || row.RequestId == Guid.Empty ||
            row.Kind is < 1 or > 3 || row.NoticeRevision != PostgresSocialConsentTransactionAuthority.DefaultNoticeRevision)
            return null;
        var actor = new AiAuthorizedActor(row.AccountId, row.ProfileId, AiModule.Social);
        var reference = new AiConsentReference(new AiOperationReference(actor, row.ConversationId, row.OperationId),
            Purpose, row.SessionEpoch, row.ModuleEpoch);
        if (!Valid(reference) || await ReadScopeAsync(db, reference, token) is null ||
            !ReferenceEquals(tx, db.Database.CurrentTransaction)) return null;
        return new(evidenceId, reference, row.RequestId, (SocialConsentInteractionKind)row.Kind,
            row.NoticeRevision, row.OfferRevision);
    }

    // Provider work/system invalidation still require independent durable authorities.

    public Task<SocialConsentPendingFenceObservation?> FencePendingAsync(SocialDbContext db,
        AiConsentReference reference, Guid attemptId, CancellationToken token)
    { token.ThrowIfCancellationRequested(); return Task.FromResult<SocialConsentPendingFenceObservation?>(null); }

    public Task<AiConsentSystemInvalidation?> ReadVerifiedSystemEventAsync(SocialDbContext db,
        Guid eventId, CancellationToken token)
    { token.ThrowIfCancellationRequested(); return Task.FromResult<AiConsentSystemInvalidation?>(null); }

    private async Task<ActorBinding?> ResolveAsync(SocialDbContext db, AiAuthorizedActor actor,
        Guid sessionId, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(db);
        token.ThrowIfCancellationRequested();
        var tx = db.Database.CurrentTransaction;
        if (tx is null || !AiOperationPolicy.ValidActor(actor) || actor.Module != AiModule.Social ||
            sessionId == Guid.Empty || !currentUser.IsAuthenticated ||
            currentUser.UserId is not Guid subject || subject == Guid.Empty)
            return null;

        // Same lock order as the canonical consent repository: Social safety before
        // the M2 session fence. All subsequent SQL is on this existing transaction.
        await db.Database.ExecuteSqlRawAsync("SELECT andril_social.social_safety_lock()", token);
        if (!await sessions.VerifyAsync(db, actor.UserId, sessionId, token)) return null;
        var epoch = await db.Database.SqlQuery<Guid?>($"""
            SELECT andril_social_ai.read_self_context_actor_epoch({subject}, {actor.UserId},
                {actor.ModuleProfileId}, {sessionId}) AS "Value"
            """).SingleOrDefaultAsync(token);
        if (!ReferenceEquals(tx, db.Database.CurrentTransaction) || epoch is not Guid current ||
            current == Guid.Empty || currentUser.UserId != subject) return null;
        return new(subject, current);
    }

    private static bool Valid(AiConsentReference reference) =>
        AiContextualConsentPolicy.ValidReference(reference) &&
        reference.Operation.Actor.Module == AiModule.Social && reference.Purpose == Purpose;

    private sealed record ActorBinding(Guid Subject, Guid ModuleEpoch);
    private sealed record InterruptedIds(Guid ConversationId, Guid OperationId, Guid RequestId, Guid EvidenceId);
    private sealed record ScopeIds(Guid ConversationId, Guid OperationId);
    private sealed record ContinuationIds(Guid OperationId, Guid EvidenceId);
    private sealed record InteractionRow(Guid EvidenceId, Guid AccountId, Guid ProfileId, Guid ConversationId,
        Guid OperationId, Guid SessionEpoch, Guid ModuleEpoch, Guid RequestId, int Kind, string NoticeRevision, Guid? OfferRevision);
}
