using Andril.AI.DTOs;

namespace Andril.AI.Interfaces;

public enum AiPrivateHistoryOutcome { Available, Denied, Unavailable }

/// <summary>Owner-only projection; no account/profile IDs or operation/accounting evidence.</summary>
public sealed record AiPrivateHistoryResult(AiPrivateHistoryOutcome Outcome,
    AiHistoryPage<AiConversationSummary>? Conversations = null, AiHistoryPage<AiHistoryMessage>? Messages = null)
{
    public override string ToString() => $"AI history: {Outcome} [private content omitted]";
}

/// <summary>Read-only production contract. Every call must use current M2 owner/lifecycle,
/// exact Learning scope, expiry/deletion checks and restricted RLS. No creation or dispatch grant.
/// The API additionally requires fresh processing/privacy authority before and after each read.</summary>
public interface IAiPrivateHistoryRepository
{
    Task<AiPrivateHistoryResult> ReadAsync(AiAuthorizedActor actor, Guid? conversationId, int limit,
        bool includeMessages, CancellationToken cancellationToken = default);
}
