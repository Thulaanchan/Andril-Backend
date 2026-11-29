using System;
using System.Threading;
using System.Threading.Tasks;
using Andril.Shared.Authentication;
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
    private readonly ICurrentUser? _currentUser;
    private readonly Func<CancellationToken, Task<Guid?>>? _currentProfileResolver;
    private readonly Func<Guid, Guid, CancellationToken, Task<bool>>? _bidirectionalBlockChecker;

    public ChatMatchAuthorizationVerifier(
        ISocialRelationshipTransactionRepository relationshipRepository,
        ICurrentUser? currentUser = null,
        Func<CancellationToken, Task<Guid?>>? currentProfileResolver = null,
        Func<Guid, Guid, CancellationToken, Task<bool>>? bidirectionalBlockChecker = null)
    {
        _relationshipRepository = relationshipRepository ?? throw new ArgumentNullException(nameof(relationshipRepository));
        _currentUser = currentUser;
        _currentProfileResolver = currentProfileResolver;
        _bidirectionalBlockChecker = bidirectionalBlockChecker;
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

        // 1. Authenticated caller identity verification
        if (_currentUser is not null)
        {
            if (!_currentUser.IsAuthenticated || !_currentUser.UserId.HasValue || _currentUser.UserId.Value == Guid.Empty)
            {
                return false;
            }
        }

        // 2. Authoritative profile ownership verification
        if (_currentProfileResolver is not null)
        {
            try
            {
                var authorizedProfileId = await _currentProfileResolver(cancellationToken);
                if (authorizedProfileId is null || authorizedProfileId == Guid.Empty || authorizedProfileId.Value != initiatorProfileId)
                {
                    // Caller does not own the initiator profile or profile is inactive/mismatched
                    return false;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                // Fail closed on profile resolution or identity authority failure
                return false;
            }
        }

        // 3. Bidirectional block check if explicit block checker is configured
        if (_bidirectionalBlockChecker is not null)
        {
            try
            {
                var isBlocked = await _bidirectionalBlockChecker(initiatorProfileId, recipientProfileId, cancellationToken);
                if (isBlocked)
                {
                    return false;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                // Fail closed on block check failure
                return false;
            }
        }

        // 4. Authoritative relationship and mutual match standing verification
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
