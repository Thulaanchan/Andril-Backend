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
/// Not registered by default; the interaction writer and deployment/cleanup contract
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

    // This slice deliberately cannot manufacture interaction or system evidence.
    public Task<SocialConsentInteractionObservation?> ReadInteractionAsync(SocialDbContext db,
        Guid evidenceId, CancellationToken token)
    { token.ThrowIfCancellationRequested(); return Task.FromResult<SocialConsentInteractionObservation?>(null); }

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
            SELECT module_epoch AS "Value" FROM andril_social_ai.read_social_contextual_actor_state({subject})
            WHERE account_id = {actor.UserId} AND profile_id = {actor.ModuleProfileId}
                AND is_adult AND is_opted_in AND is_active AND NOT is_restricted AND is_owner_active
            """).SingleOrDefaultAsync(token);
        if (!ReferenceEquals(tx, db.Database.CurrentTransaction) || epoch is not Guid current ||
            current == Guid.Empty || currentUser.UserId != subject) return null;
        return new(subject, current);
    }

    private static bool Valid(AiConsentReference reference) =>
        AiContextualConsentPolicy.ValidReference(reference) &&
        reference.Operation.Actor.Module == AiModule.Social && reference.Purpose == Purpose;

    private sealed record ActorBinding(Guid Subject, Guid ModuleEpoch);
    private sealed record ScopeIds(Guid ConversationId, Guid OperationId);
}
