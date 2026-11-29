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
    public async Task VerifyActiveMatchAsync_WhenMatched_ReturnsTrue()
    {
        var idA = Guid.NewGuid();
        var idB = Guid.NewGuid();
        var pairKey = new SocialProfilePairKey(idA, idB);
        _fakeRepository.SetState(pairKey, SocialRelationshipState.Matched);

        var verifier = new ChatMatchAuthorizationVerifier(_fakeRepository);
        var result = await verifier.VerifyActiveMatchAsync(idA, idB);

        Assert.True(result);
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

        var verifier = new ChatMatchAuthorizationVerifier(
            _fakeRepository,
            bidirectionalBlockChecker: (init, recip, ct) => Task.FromResult(true));

        var result = await verifier.VerifyActiveMatchAsync(idA, idB);
        Assert.False(result);
    }

    [Fact]
    public async Task VerifyActiveMatchAsync_WhenBidirectionalBlockThrowsCancellation_Propagates()
    {
        var idA = Guid.NewGuid();
        var idB = Guid.NewGuid();

        var verifier = new ChatMatchAuthorizationVerifier(
            _fakeRepository,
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

        var verifier = new ChatMatchAuthorizationVerifier(
            _fakeRepository,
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
        var unauthenticatedUser = new FakeCurrentUser(userId: null, isAuthenticated: false);
        var callerProfileId = Guid.NewGuid();
        var targetProfileId = Guid.NewGuid();

        var verifier = new ChatMatchAuthorizationVerifier(
            _fakeRepository,
            currentUser: unauthenticatedUser,
            currentProfileResolver: ct => Task.FromResult<Guid?>(callerProfileId));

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
    public async Task DenyAllChatMatchAuthorizationVerifier_AlwaysReturnsFalse()
    {
        var verifier = new DenyAllChatMatchAuthorizationVerifier();
        var result = await verifier.VerifyActiveMatchAsync(Guid.NewGuid(), Guid.NewGuid());
        Assert.False(result);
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

        public void SetState(SocialProfilePairKey key, SocialRelationshipState state) => _state = state;

        public Task<SocialRelationshipSnapshot> GetRelationshipStateAsync(
            SocialProfilePairKey pairKey,
            Guid requestingProfileId,
            CancellationToken cancellationToken = default)
        {
            if (ThrowOnRead) throw new InvalidOperationException("Simulated store failure");
            if (ReturnNullSnapshot) return Task.FromResult<SocialRelationshipSnapshot>(null!);

            var snapshot = new SocialRelationshipSnapshot(pairKey, _state);
            return Task.FromResult(snapshot);
        }

        public Task<SocialDirectionalInterest?> GetDirectionalInterestAsync(SocialProfilePairKey pairKey, Guid actingProfileId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<SocialDirectionalInterest?> GetReciprocalInterestAsync(SocialProfilePairKey pairKey, Guid actingProfileId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<SocialInterestTransactionResult> RecordInterestAndTryMatchAsync(SocialProfilePairKey pairKey, Guid actingProfileId, bool isPositive, DateTime timestampUtc, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<SocialRevocationTransactionResult> RevokeMatchAsync(SocialProfilePairKey pairKey, Guid actingProfileId, DateTime timestampUtc, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }
}
