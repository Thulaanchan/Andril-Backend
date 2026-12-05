using Andril.AI.DTOs;
using Andril.AI.Interfaces;
using Andril.AI.Policies;
using Andril.Persistence.DbContexts;

namespace Andril.Persistence.Repositories.AI;

/// <summary>
/// C02 transaction-bound evidence boundary. No permissive production implementation is supplied.
/// Every positive result requires independently authenticated, persisted evidence under the caller's
/// existing transaction. Client UUIDs, JWT presence, and module membership alone are not evidence.
/// </summary>
public interface ISocialConsentRuntimeEvidence
{
    /// <summary>Verify active durable session, self-scoped Social conversation/operation, current
    /// module epoch, recovery and revocation fences; hold relevant authorization until commit.</summary>
    Task<bool> VerifyLiveScopeAsync(SocialDbContext database, AiOperationReference operation,
        Guid sessionEpoch, Guid moduleEpoch, CancellationToken token);

    /// <summary>Resolve the exact server-issued explicit new-request event for this actor and operation.</summary>
    Task<bool> VerifyExplicitRequestAsync(SocialDbContext database, AiConsentOfferRequest request,
        CancellationToken token);

    /// <summary>Resolve the exact recorded Allow/Not now interaction, offer revision and scope.</summary>
    Task<bool> VerifyDecisionAsync(SocialDbContext database, AiConsentDecisionRequest request,
        CancellationToken token);

    /// <summary>Durably fence the exact pending attempt and its late-reply work in the same transaction.</summary>
    Task<bool> FencePendingAsync(SocialDbContext database, AiConsentReference reference, Guid attemptId,
        CancellationToken token);

    /// <summary>Authenticate the system caller and resolve the exact authoritative lifecycle event,
    /// including when the original end-user session no longer exists.</summary>
    Task<bool> VerifySystemEventAsync(SocialDbContext database, AiConsentSystemInvalidation evidence,
        CancellationToken token);
}
