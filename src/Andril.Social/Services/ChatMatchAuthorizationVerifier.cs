using System;
using System.Threading;
using System.Threading.Tasks;
using Andril.Shared.Contracts;
using Andril.Social.Interfaces;
using Andril.Social.Matching;

namespace Andril.Social.Services;

/// <summary>
/// Authoritative implementation of <see cref="IChatMatchAuthorizationVerifier"/> querying
/// the Social relationship repository to verify active reciprocal match standing.
/// </summary>
public sealed class ChatMatchAuthorizationVerifier : IChatMatchAuthorizationVerifier
{
    private readonly ISocialRelationshipTransactionRepository _relationshipRepository;

    public ChatMatchAuthorizationVerifier(ISocialRelationshipTransactionRepository relationshipRepository)
    {
        _relationshipRepository = relationshipRepository ?? throw new ArgumentNullException(nameof(relationshipRepository));
    }

    public async Task<bool> VerifyActiveMatchAsync(
        Guid initiatorProfileId,
        Guid recipientProfileId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (initiatorProfileId == Guid.Empty || recipientProfileId == Guid.Empty || initiatorProfileId == recipientProfileId)
        {
            return false;
        }

        try
        {
            var pairKey = new SocialProfilePairKey(initiatorProfileId, recipientProfileId);
            var snapshot = await _relationshipRepository.GetRelationshipStateAsync(
                pairKey,
                initiatorProfileId,
                cancellationToken);

            return snapshot is not null && snapshot.State == SocialRelationshipState.Matched;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            // Fail closed on security violations, profile standing denials, or store errors
            return false;
        }
    }
}
