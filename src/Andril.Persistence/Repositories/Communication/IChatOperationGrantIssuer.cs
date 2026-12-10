namespace Andril.Persistence.Repositories.Communication;

/// <summary>
/// Issues a short-lived database grant only after rechecking authoritative
/// caller or server evidence for this exact operation. The issuer uses a
/// separate database login that the Messaging runtime login cannot assume.
/// </summary>
public interface IChatOperationGrantIssuer
{
    Task<ChatIssuedOperationGrant?> IssueAsync(ChatOperationGrantScope scope, int backendPid,
        long transactionId, CancellationToken cancellationToken);
}

public sealed record ChatIssuedOperationGrant(Guid Token, Guid? AccountId);

public sealed record ChatOperationGrantScope(
    string Operation,
    Guid? SubjectId,
    string? Module,
    Guid? ActorProfileId,
    Guid? ConversationId,
    Guid? ResourceId = null,
    string? ResourceText = null,
    string? ResourceAux = null,
    Guid? GroupId = null);
