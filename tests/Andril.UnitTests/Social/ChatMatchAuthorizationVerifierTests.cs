using System;
using System.Threading;
using System.Threading.Tasks;
using Andril.Shared.Authentication;
using Andril.Shared.Contracts;
using Andril.Social.Entities;
using Andril.Social.Interfaces;
using Andril.Social.Matching;
using Andril.Social.Services;
using Xunit;

namespace Andril.UnitTests.Social;

public sealed class ChatMatchAuthorizationVerifierTests
{
    private readonly FakeRelationshipTransactionRepository _fakeRepository = new();

    [Fact]
    public void Constructor_WithNullRepository_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => new ChatMatchAuthorizationVerifier(null!));
    }

    [Fact]
    public async Task VerifyActiveMatchAsync_WithEmptyInitiator_ReturnsFalse()
    {
        var verifier = new ChatMatchAuthorizationVerifier(_fakeRepository);
        var result = await verifier.VerifyActiveMatchAsync(Guid.Empty, Guid.NewGuid());
        Assert.False(result);
    }

    [Fact]
    public async Task VerifyActiveMatchAsync_WithEmptyRecipient_ReturnsFalse()
    {
        var verifier = new ChatMatchAuthorizationVerifier(_fakeRepository);
        var result = await verifier.VerifyActiveMatchAsync(Guid.NewGuid(), Guid.Empty);
        Assert.False(result);
    }

    [Fact]
    public async Task VerifyActiveMatchAsync_WithIdenticalProfiles_ReturnsFalse()
    {
        var profileId = Guid.NewGuid();
        var verifier = new ChatMatchAuthorizationVerifier(_fakeRepository);
        var result = await verifier.VerifyActiveMatchAsync(profileId, profileId);
        Assert.False(result);
    }

    [Fact]
    public async Task VerifyActiveMatchAsync_WhenMissingMandatoryAuthorities_FailsClosedReturningFalse()
    {
        var idA = Guid.NewGuid();
        var idB = Guid.NewGuid();
        var pairKey = new SocialProfilePairKey(idA, idB);
        _fakeRepository.SetState(pairKey, SocialRelationshipState.Matched);

        var verifier = new ChatMatchAuthorizationVerifier(_fakeRepository);
        var result = await verifier.VerifyActiveMatchAsync(idA, idB);

        Assert.False(result);
    }

    [Fact]
    public async Task VerifyActiveMatchAsync_WhenMissingProfileResolver_FailsClosedReturningFalse()
    {
        var idA = Guid.NewGuid();
        var idB = Guid.NewGuid();
        var pairKey = new SocialProfilePairKey(idA, idB);
        _fakeRepository.SetState(pairKey, SocialRelationshipState.Matched);

        var authenticatedUser = new FakeCurrentUser(Guid.NewGuid(), isAuthenticated: true);
        var verifier = new ChatMatchAuthorizationVerifier(
            _fakeRepository,
            currentUser: authenticatedUser,
            currentProfileResolver: null,
            bidirectionalBlockChecker: (init, recip, ct) => Task.FromResult(false));

        var result = await verifier.VerifyActiveMatchAsync(idA, idB);
        Assert.False(result);
    }

    [Fact]
    public async Task VerifyActiveMatchAsync_WhenMissingBlockChecker_FailsClosedReturningFalse()
    {
        var idA = Guid.NewGuid();
        var idB = Guid.NewGuid();
        var pairKey = new SocialProfilePairKey(idA, idB);
        _fakeRepository.SetState(pairKey, SocialRelationshipState.Matched);

        var authenticatedUser = new FakeCurrentUser(Guid.NewGuid(), isAuthenticated: true);
        var verifier = new ChatMatchAuthorizationVerifier(
            _fakeRepository,
            currentUser: authenticatedUser,
            currentProfileResolver: ct => Task.FromResult<Guid?>(idA),
            bidirectionalBlockChecker: null);

        var result = await verifier.VerifyActiveMatchAsync(idA, idB);
        Assert.False(result);
    }

    [Theory]
    [InlineData(SocialRelationshipState.None)]
    [InlineData(SocialRelationshipState.PendingUnilateral)]
    [InlineData(SocialRelationshipState.Passed)]
    [InlineData(SocialRelationshipState.Revoked)]
    public async Task VerifyActiveMatchAsync_WhenNotMatched_ReturnsFalse(SocialRelationshipState state)
    {
        var idA = Guid.NewGuid();
        var idB = Guid.NewGuid();
        var pairKey = new SocialProfilePairKey(idA, idB);
        _fakeRepository.SetState(pairKey, state);

        var verifier = new ChatMatchAuthorizationVerifier(_fakeRepository);
        var result = await verifier.VerifyActiveMatchAsync(idA, idB);

        Assert.False(result);
    }

    [Fact]
    public async Task VerifyActiveMatchAsync_WhenRepositoryThrows_FailsClosedReturningFalse()
    {
        var idA = Guid.NewGuid();
        var idB = Guid.NewGuid();
        _fakeRepository.ThrowOnRead = true;

        var verifier = new ChatMatchAuthorizationVerifier(_fakeRepository);
        var result = await verifier.VerifyActiveMatchAsync(idA, idB);

        Assert.False(result);
    }

    [Fact]
    public async Task VerifyActiveMatchAsync_WhenCancelled_ThrowsOperationCanceledException()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var verifier = new ChatMatchAuthorizationVerifier(_fakeRepository);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            verifier.VerifyActiveMatchAsync(Guid.NewGuid(), Guid.NewGuid(), cts.Token));
    }

    [Fact]
    public async Task VerifyActiveMatchAsync_WhenCallerUnauthenticated_ReturnsFalse()
    {
        var unauthenticatedUser = new FakeCurrentUser(Guid.NewGuid(), isAuthenticated: false);
        var verifier = new ChatMatchAuthorizationVerifier(_fakeRepository, currentUser: unauthenticatedUser);

        var result = await verifier.VerifyActiveMatchAsync(Guid.NewGuid(), Guid.NewGuid());
        Assert.False(result);
    }

    [Fact]
    public async Task VerifyActiveMatchAsync_WhenCallerHasEmptyUserId_ReturnsFalse()
    {
        var emptyUser = new FakeCurrentUser(Guid.Empty, isAuthenticated: true);
        var verifier = new ChatMatchAuthorizationVerifier(_fakeRepository, currentUser: emptyUser);

        var result = await verifier.VerifyActiveMatchAsync(Guid.NewGuid(), Guid.NewGuid());
        Assert.False(result);
    }

    [Fact]
    public async Task VerifyActiveMatchAsync_WhenProfileOwnershipMismatched_ReturnsFalse()
    {
        var authenticatedUser = new FakeCurrentUser(Guid.NewGuid(), isAuthenticated: true);
        var actualProfileId = Guid.NewGuid();
        var spoofedProfileId = Guid.NewGuid();

        var verifier = new ChatMatchAuthorizationVerifier(
            _fakeRepository,
            currentUser: authenticatedUser,
            currentProfileResolver: ct => Task.FromResult<Guid?>(actualProfileId));

        var result = await verifier.VerifyActiveMatchAsync(spoofedProfileId, Guid.NewGuid());
        Assert.False(result);
    }

    [Fact]
    public async Task VerifyActiveMatchAsync_WhenProfileOwnershipReturnsNull_ReturnsFalse()
    {
        var authenticatedUser = new FakeCurrentUser(Guid.NewGuid(), isAuthenticated: true);

        var verifier = new ChatMatchAuthorizationVerifier(
            _fakeRepository,
            currentUser: authenticatedUser,
            currentProfileResolver: ct => Task.FromResult<Guid?>(null));

        var result = await verifier.VerifyActiveMatchAsync(Guid.NewGuid(), Guid.NewGuid());
        Assert.False(result);
    }

    [Fact]
    public async Task VerifyActiveMatchAsync_WhenProfileOwnershipThrowsCancellation_Propagates()
    {
        using var cts = new CancellationTokenSource();
        var authenticatedUser = new FakeCurrentUser(Guid.NewGuid(), isAuthenticated: true);

        var verifier = new ChatMatchAuthorizationVerifier(
            _fakeRepository,
            currentUser: authenticatedUser,
            currentProfileResolver: ct => throw new OperationCanceledException());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            verifier.VerifyActiveMatchAsync(Guid.NewGuid(), Guid.NewGuid(), cts.Token));
    }

    [Fact]
    public async Task VerifyActiveMatchAsync_WhenProfileOwnershipThrowsUnexpected_FailsClosedReturningFalse()
    {
        var authenticatedUser = new FakeCurrentUser(Guid.NewGuid(), isAuthenticated: true);

        var verifier = new ChatMatchAuthorizationVerifier(
            _fakeRepository,
            currentUser: authenticatedUser,
            currentProfileResolver: ct => throw new InvalidOperationException("Profile authority offline"));

        var result = await verifier.VerifyActiveMatchAsync(Guid.NewGuid(), Guid.NewGuid());
        Assert.False(result);
    }

    [Fact]
    public async Task VerifyActiveMatchAsync_WhenBidirectionalBlockActive_ReturnsFalse()
    {
        var idA = Guid.NewGuid();
        var idB = Guid.NewGuid();
        var pairKey = new SocialProfilePairKey(idA, idB);
        _fakeRepository.SetState(pairKey, SocialRelationshipState.Matched);

        var authenticatedUser = new FakeCurrentUser(Guid.NewGuid(), isAuthenticated: true);
        var verifier = new ChatMatchAuthorizationVerifier(
            _fakeRepository,
            currentUser: authenticatedUser,
            currentProfileResolver: ct => Task.FromResult<Guid?>(idA),
            bidirectionalBlockChecker: (init, recip, ct) => Task.FromResult(true));

        var result = await verifier.VerifyActiveMatchAsync(idA, idB);
        Assert.False(result);
    }

    [Fact]
    public async Task VerifyActiveMatchAsync_WhenBidirectionalBlockThrowsCancellation_Propagates()
    {
        var idA = Guid.NewGuid();
        var idB = Guid.NewGuid();

        var authenticatedUser = new FakeCurrentUser(Guid.NewGuid(), isAuthenticated: true);
        var verifier = new ChatMatchAuthorizationVerifier(
            _fakeRepository,
            currentUser: authenticatedUser,
            currentProfileResolver: ct => Task.FromResult<Guid?>(idA),
            bidirectionalBlockChecker: (init, recip, ct) => throw new OperationCanceledException());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            verifier.VerifyActiveMatchAsync(idA, idB));
    }

    [Fact]
    public async Task VerifyActiveMatchAsync_WhenBidirectionalBlockThrowsUnexpected_FailsClosedReturningFalse()
    {
        var idA = Guid.NewGuid();
        var idB = Guid.NewGuid();
        var pairKey = new SocialProfilePairKey(idA, idB);
        _fakeRepository.SetState(pairKey, SocialRelationshipState.Matched);

        var authenticatedUser = new FakeCurrentUser(Guid.NewGuid(), isAuthenticated: true);
        var verifier = new ChatMatchAuthorizationVerifier(
            _fakeRepository,
            currentUser: authenticatedUser,
            currentProfileResolver: ct => Task.FromResult<Guid?>(idA),
            bidirectionalBlockChecker: (init, recip, ct) => throw new InvalidOperationException("Safety cluster unavailable"));

        var result = await verifier.VerifyActiveMatchAsync(idA, idB);
        Assert.False(result);
    }

    [Fact]
    public async Task VerifyActiveMatchAsync_WhenAuthenticatedOwnedAndNotBlocked_AndMatched_ReturnsTrue()
    {
        var idA = Guid.NewGuid();
        var idB = Guid.NewGuid();
        var pairKey = new SocialProfilePairKey(idA, idB);
        _fakeRepository.SetState(pairKey, SocialRelationshipState.Matched);

        var authenticatedUser = new FakeCurrentUser(Guid.NewGuid(), isAuthenticated: true);

        var verifier = new ChatMatchAuthorizationVerifier(
            _fakeRepository,
            currentUser: authenticatedUser,
            currentProfileResolver: ct => Task.FromResult<Guid?>(idA),
            bidirectionalBlockChecker: (init, recip, ct) => Task.FromResult(false));

        var result = await verifier.VerifyActiveMatchAsync(idA, idB);
        Assert.True(result);
    }

    [Fact]
    public async Task VerifyActiveMatchAsync_WhenProfileResolutionReturnsEmptyGuid_ReturnsFalse()
    {
        var authenticatedUser = new FakeCurrentUser(Guid.NewGuid(), isAuthenticated: true);

        var verifier = new ChatMatchAuthorizationVerifier(
            _fakeRepository,
            currentUser: authenticatedUser,
            currentProfileResolver: ct => Task.FromResult<Guid?>(Guid.Empty));

        var result = await verifier.VerifyActiveMatchAsync(Guid.NewGuid(), Guid.NewGuid());
        Assert.False(result);
    }

    [Fact]
    public async Task VerifyActiveMatchAsync_WhenRepositoryReturnsNullSnapshot_FailsClosedReturningFalse()
    {
        var idA = Guid.NewGuid();
        var idB = Guid.NewGuid();
        _fakeRepository.ReturnNullSnapshot = true;

        var verifier = new ChatMatchAuthorizationVerifier(_fakeRepository);
        var result = await verifier.VerifyActiveMatchAsync(idA, idB);

        Assert.False(result);
    }

    [Fact]
    public async Task VerifyActiveMatchAsync_WhenPreCancelled_ThrowsOperationCanceledExceptionImmediately()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var verifier = new ChatMatchAuthorizationVerifier(_fakeRepository);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            verifier.VerifyActiveMatchAsync(Guid.NewGuid(), Guid.NewGuid(), cts.Token));
    }

    [Fact]
    public async Task VerifyActiveMatchAsync_WhenSessionFreshnessValid_AndReciprocalActive_ReturnsTrue()
    {
        var callerUserId = Guid.NewGuid();
        var callerProfileId = Guid.NewGuid();
        var targetProfileId = Guid.NewGuid();

        var pairKey = new SocialProfilePairKey(callerProfileId, targetProfileId);
        _fakeRepository.SetState(pairKey, SocialRelationshipState.Matched);

        var authenticatedUser = new FakeCurrentUser(callerUserId, isAuthenticated: true);
        var verifier = new ChatMatchAuthorizationVerifier(
            _fakeRepository,
            currentUser: authenticatedUser,
            currentProfileResolver: ct => Task.FromResult<Guid?>(callerProfileId),
            bidirectionalBlockChecker: (init, recip, ct) => Task.FromResult(false));

        var authorized = await verifier.VerifyActiveMatchAsync(callerProfileId, targetProfileId);
        Assert.True(authorized);
    }

    [Fact]
    public async Task VerifyActiveMatchAsync_WhenCallerSessionRevokedOrLoggedOutDuringVerification_FailsClosedReturningFalse()
    {
        var dynamicUser = new DynamicCurrentUser(Guid.NewGuid(), isAuthenticated: true);
        var callerProfileId = Guid.NewGuid();
        var targetProfileId = Guid.NewGuid();
        var pairKey = new SocialProfilePairKey(callerProfileId, targetProfileId);
        _fakeRepository.SetState(pairKey, SocialRelationshipState.Matched);

        var verifier = new ChatMatchAuthorizationVerifier(
            _fakeRepository,
            currentUser: dynamicUser,
            currentProfileResolver: ct =>
            {
                // Invalidate session dynamically during profile resolution
                dynamicUser.IsAuthenticated = false;
                dynamicUser.UserId = null;
                return Task.FromResult<Guid?>(callerProfileId);
            },
            bidirectionalBlockChecker: (init, recip, ct) => Task.FromResult(false));

        var authorized = await verifier.VerifyActiveMatchAsync(callerProfileId, targetProfileId);
        Assert.False(authorized);
    }

    [Fact]
    public async Task VerifyActiveMatchAsync_WhenBothProfilesValid_ButStateIsRevoked_ReturnsFalse()
    {
        var idA = Guid.NewGuid();
        var idB = Guid.NewGuid();
        var pairKey = new SocialProfilePairKey(idA, idB);
        _fakeRepository.SetState(pairKey, SocialRelationshipState.Revoked);

        var authenticatedUser = new FakeCurrentUser(Guid.NewGuid(), isAuthenticated: true);
        var verifier = new ChatMatchAuthorizationVerifier(
            _fakeRepository,
            currentUser: authenticatedUser,
            currentProfileResolver: ct => Task.FromResult<Guid?>(idA),
            bidirectionalBlockChecker: (init, recip, ct) => Task.FromResult(false));

        var result = await verifier.VerifyActiveMatchAsync(idA, idB);
        Assert.False(result);
    }

    [Fact]
    public async Task VerifyActiveMatchAsync_WhenMatchRevokedConcurrentlyDuringLookup_ReturnsFalse()
    {
        var idA = Guid.NewGuid();
        var idB = Guid.NewGuid();
        var pairKey = new SocialProfilePairKey(idA, idB);
        _fakeRepository.SetState(pairKey, SocialRelationshipState.Matched);

        _fakeRepository.OnBeforeReadAsync = async ct =>
        {
            await Task.Yield();
            _fakeRepository.SetState(pairKey, SocialRelationshipState.Revoked);
        };

        var authenticatedUser = new FakeCurrentUser(Guid.NewGuid(), isAuthenticated: true);
        var verifier = new ChatMatchAuthorizationVerifier(
            _fakeRepository,
            currentUser: authenticatedUser,
            currentProfileResolver: ct => Task.FromResult<Guid?>(idA),
            bidirectionalBlockChecker: (init, recip, ct) => Task.FromResult(false));

        var result = await verifier.VerifyActiveMatchAsync(idA, idB);
        Assert.False(result);
    }

    [Fact]
    public async Task VerifyActiveMatchAsync_WhenBlockCreatedConcurrentlyDuringAuthorization_ReturnsFalse()
    {
        var idA = Guid.NewGuid();
        var idB = Guid.NewGuid();
        var pairKey = new SocialProfilePairKey(idA, idB);
        _fakeRepository.SetState(pairKey, SocialRelationshipState.Matched);

        var isBlockActive = false;
        var authenticatedUser = new FakeCurrentUser(Guid.NewGuid(), isAuthenticated: true);

        var verifier = new ChatMatchAuthorizationVerifier(
            _fakeRepository,
            currentUser: authenticatedUser,
            currentProfileResolver: ct =>
            {
                isBlockActive = true;
                return Task.FromResult<Guid?>(idA);
            },
            bidirectionalBlockChecker: (init, recip, ct) => Task.FromResult(isBlockActive));

        var result = await verifier.VerifyActiveMatchAsync(idA, idB);
        Assert.False(result);
    }

    [Fact]
    public async Task VerifyActiveMatchAsync_WhenProfileDeactivatedConcurrentlyDuringResolution_FailsClosed()
    {
        var idA = Guid.NewGuid();
        var idB = Guid.NewGuid();
        var pairKey = new SocialProfilePairKey(idA, idB);
        _fakeRepository.SetState(pairKey, SocialRelationshipState.Matched);

        var authenticatedUser = new FakeCurrentUser(Guid.NewGuid(), isAuthenticated: true);
        var verifier = new ChatMatchAuthorizationVerifier(
            _fakeRepository,
            currentUser: authenticatedUser,
            currentProfileResolver: ct => throw new InvalidOperationException("Profile deactivated concurrently"),
            bidirectionalBlockChecker: (init, recip, ct) => Task.FromResult(false));

        var result = await verifier.VerifyActiveMatchAsync(idA, idB);
        Assert.False(result);
    }

    [Fact]
    public async Task VerifyActiveMatchAsync_WhenMatchRevokedViaTransaction_RejectsStaleEvidenceImmediately()
    {
        var idA = Guid.NewGuid();
        var idB = Guid.NewGuid();
        var pairKey = new SocialProfilePairKey(idA, idB);
        _fakeRepository.SetState(pairKey, SocialRelationshipState.Matched);

        var authenticatedUser = new FakeCurrentUser(Guid.NewGuid(), isAuthenticated: true);
        var verifier = new ChatMatchAuthorizationVerifier(
            _fakeRepository,
            currentUser: authenticatedUser,
            currentProfileResolver: ct => Task.FromResult<Guid?>(idA),
            bidirectionalBlockChecker: (init, recip, ct) => Task.FromResult(false));

        var initialResult = await verifier.VerifyActiveMatchAsync(idA, idB);
        Assert.True(initialResult);

        var revokeResult = await _fakeRepository.RevokeMatchAsync(pairKey, idA, DateTime.UtcNow);
        Assert.True(revokeResult.Success);
        Assert.True(revokeResult.MatchRevoked);

        var postRevokeResult = await verifier.VerifyActiveMatchAsync(idA, idB);
        Assert.False(postRevokeResult);
    }

    [Fact]
    public async Task VerifyActiveMatchAsync_ConcurrentMultiThreadedEvaluations_HandlesInterleavedRevocationsDeterministically()
    {
        var idA = Guid.NewGuid();
        var idB = Guid.NewGuid();
        var pairKey = new SocialProfilePairKey(idA, idB);
        _fakeRepository.SetState(pairKey, SocialRelationshipState.Matched);

        var authenticatedUser = new FakeCurrentUser(Guid.NewGuid(), isAuthenticated: true);
        var verifier = new ChatMatchAuthorizationVerifier(
            _fakeRepository,
            currentUser: authenticatedUser,
            currentProfileResolver: ct => Task.FromResult<Guid?>(idA),
            bidirectionalBlockChecker: (init, recip, ct) => Task.FromResult(false));

        var tasks = new Task<bool>[30];
        for (var i = 0; i < 30; i++)
        {
            var index = i;
            tasks[i] = Task.Run(async () =>
            {
                if (index == 15)
                {
                    await _fakeRepository.RevokeMatchAsync(pairKey, idA, DateTime.UtcNow);
                }
                return await verifier.VerifyActiveMatchAsync(idA, idB);
            });
        }

        var results = await Task.WhenAll(tasks);
        Assert.NotEmpty(results);
        Assert.Equal(30, results.Length);
        Assert.Contains(false, results);

        var finalResult = await verifier.VerifyActiveMatchAsync(idA, idB);
        Assert.False(finalResult);
    }

    [Fact]
    public async Task DenyAllChatMatchAuthorizationVerifier_AlwaysReturnsFalse()
    {
        var verifier = new DenyAllChatMatchAuthorizationVerifier();
        var result = await verifier.VerifyActiveMatchAsync(Guid.NewGuid(), Guid.NewGuid());
        Assert.False(result);
    }

    private sealed class DynamicCurrentUser(Guid? userId, bool isAuthenticated) : ICurrentUser
    {
        public Guid? UserId { get; set; } = userId;
        public bool IsAuthenticated { get; set; } = isAuthenticated;
    }

    private sealed class FakeCurrentUser(Guid? userId, bool isAuthenticated) : ICurrentUser
    {
        public Guid? UserId { get; } = userId;
        public bool IsAuthenticated { get; } = isAuthenticated;
    }

    private sealed class FakeRelationshipTransactionRepository : ISocialRelationshipTransactionRepository
    {
        private SocialRelationshipState _state = SocialRelationshipState.None;
        public bool ThrowOnRead { get; set; }
        public bool ReturnNullSnapshot { get; set; }
        public Func<CancellationToken, Task>? OnBeforeReadAsync { get; set; }

        public void SetState(SocialProfilePairKey key, SocialRelationshipState state) => _state = state;

        public async Task<SocialRelationshipSnapshot> GetRelationshipStateAsync(
            SocialProfilePairKey pairKey,
            Guid requestingProfileId,
            CancellationToken cancellationToken = default)
        {
            if (OnBeforeReadAsync is not null)
            {
                await OnBeforeReadAsync(cancellationToken);
            }

            if (ThrowOnRead) throw new InvalidOperationException("Simulated store failure");
            if (ReturnNullSnapshot) return null!;

            var snapshot = new SocialRelationshipSnapshot(pairKey, _state);
            return snapshot;
        }

        public Task<SocialDirectionalInterest?> GetDirectionalInterestAsync(SocialProfilePairKey pairKey, Guid actingProfileId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<SocialDirectionalInterest?> GetReciprocalInterestAsync(SocialProfilePairKey pairKey, Guid actingProfileId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<SocialInterestTransactionResult> RecordInterestAndTryMatchAsync(SocialProfilePairKey pairKey, Guid actingProfileId, bool isPositive, DateTime timestampUtc, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<SocialRevocationTransactionResult> RevokeMatchAsync(SocialProfilePairKey pairKey, Guid actingProfileId, DateTime timestampUtc, CancellationToken cancellationToken = default)
        {
            _state = SocialRelationshipState.Revoked;
            return Task.FromResult(new SocialRevocationTransactionResult(true, true, Guid.NewGuid(), timestampUtc));
        }
    }
}
