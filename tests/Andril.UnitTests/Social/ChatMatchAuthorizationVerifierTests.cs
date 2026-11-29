using System;
using System.Threading;
using System.Threading.Tasks;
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
    public async Task DenyAllChatMatchAuthorizationVerifier_AlwaysReturnsFalse()
    {
        var verifier = new DenyAllChatMatchAuthorizationVerifier();
        var result = await verifier.VerifyActiveMatchAsync(Guid.NewGuid(), Guid.NewGuid());
        Assert.False(result);
    }

    private sealed class FakeRelationshipTransactionRepository : ISocialRelationshipTransactionRepository
    {
        private SocialRelationshipState _state = SocialRelationshipState.None;
        public bool ThrowOnRead { get; set; }

        public void SetState(SocialProfilePairKey key, SocialRelationshipState state) => _state = state;

        public Task<SocialRelationshipSnapshot> GetRelationshipStateAsync(
            SocialProfilePairKey pairKey,
            Guid requestingProfileId,
            CancellationToken cancellationToken = default)
        {
            if (ThrowOnRead) throw new InvalidOperationException("Simulated store failure");

            var snapshot = new SocialRelationshipSnapshot(pairKey, _state);
            return Task.FromResult(snapshot);
        }

        public Task<SocialDirectionalInterest?> GetDirectionalInterestAsync(SocialProfilePairKey pairKey, Guid actingProfileId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<SocialDirectionalInterest?> GetReciprocalInterestAsync(SocialProfilePairKey pairKey, Guid actingProfileId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<SocialInterestTransactionResult> RecordInterestAndTryMatchAsync(SocialProfilePairKey pairKey, Guid actingProfileId, bool isPositive, DateTime timestampUtc, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<SocialRevocationTransactionResult> RevokeMatchAsync(SocialProfilePairKey pairKey, Guid actingProfileId, DateTime timestampUtc, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }
}
