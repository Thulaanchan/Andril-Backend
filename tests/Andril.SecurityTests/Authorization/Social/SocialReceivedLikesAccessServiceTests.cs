#nullable enable
using Andril.API.Authorization.Social;
using Andril.Common.Accounts;
using Andril.Common.Accounts.Profiles;
using Andril.Shared.Authentication;
using Andril.Social.Entities;
using Andril.Social.Interfaces;
using Andril.Social.Matching;
using Xunit;
namespace Andril.SecurityTests.Authorization.Social;

public sealed class SocialReceivedLikesAccessServiceTests
{
    [Fact]
    public async Task ExplicitCurrentAcknowledgementRequiredBeforeRepositoryCall()
    { var f = new Fixture(); await Assert.ThrowsAsync<ArgumentException>(() => f.Service.AcknowledgeAsync(SocialReceivedLikesPolicy.Version, false)); await Assert.ThrowsAsync<ArgumentException>(() => f.Service.AcknowledgeAsync("old", true)); Assert.Equal(0, f.Repo.Calls); var ack = await f.Service.AcknowledgeAsync(SocialReceivedLikesPolicy.Version, true); Assert.Equal(f.Repo.Ack, ack); Assert.Equal(f.Owner, f.Repo.Owner); }
    [Fact]
    public async Task AnonymousForeignModuleAndCancellationCannotRead()
    { var f = new Fixture(); f.User.UserId = null; await Assert.ThrowsAsync<ProfileAccessDeniedException>(() => f.Service.ListAsync(20, null)); f.User.UserId = Guid.NewGuid(); f.Profiles.Module = "hobbies"; await Assert.ThrowsAsync<ProfileAccessDeniedException>(() => f.Service.ListAsync(20, null)); Assert.Equal(0, f.Repo.Calls); using var cancel = new CancellationTokenSource(); cancel.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => f.Service.ListAsync(20, null, cancel.Token)); }
    [Fact]
    public async Task IdentityChangeAfterAwaitCannotReleasePage()
    { var f = new Fixture(); f.Repo.OnRead = () => f.User.UserId = Guid.NewGuid(); await Assert.ThrowsAsync<ProfileAccessDeniedException>(() => f.Service.ListAsync(20, null)); }
    [Fact]
    public async Task OwnedPaginationUsesBoundCursorAndDoesNotExposeLookahead()
    { var f = new Fixture(); var first = new SocialRelationshipListEntry(Guid.NewGuid(), "First", DateTime.UtcNow, null); var second = new SocialRelationshipListEntry(Guid.NewGuid(), "Second", first.RecordedAtUtc.AddSeconds(-1), null); f.Repo.Rows = [first, second]; var page = await f.Service.ListAsync(1, null); Assert.Single(page.Items); Assert.Equal(34, page.NextCursor!.Length); f.Repo.Rows = [second]; var next = await f.Service.ListAsync(1, page.NextCursor); Assert.Equal(new SocialRelationshipListAnchor(first.RecordedAtUtc, first.PeerProfileId), f.Repo.Before); Assert.Single(next.Items); Assert.Null(next.NextCursor); Assert.Equal(f.Owner, f.Repo.Owner); f.Repo.Rows = []; Assert.Empty((await f.Service.ListAsync(20, null)).Items); }
    [Fact]
    public async Task InvalidBoundsAndForeignCursorAreRejected()
    { var f = new Fixture(); foreach (var size in new[] { 0, 51 }) await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => f.Service.ListAsync(size, null)); await Assert.ThrowsAsync<ArgumentException>(() => f.Service.ListAsync(20, "invalid")); var bytes = new byte[25]; bytes[0] = 1; await Assert.ThrowsAsync<ArgumentException>(() => f.Service.ListAsync(20, Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlEncode(bytes))); Assert.Equal(0, f.Repo.Calls); }
    [Fact]
    public async Task MalformedProviderPageAndAcknowledgementFailClosed()
    { var f = new Fixture(); f.Repo.Rows = [new(f.Owner, "Self", DateTime.UtcNow, null)]; await Assert.ThrowsAsync<AccountStoreUnavailableException>(() => f.Service.ListAsync(20, null)); f.Repo.Ack = new(Guid.Empty, SocialReceivedLikesPolicy.Version, DateTime.UtcNow, Guid.NewGuid()); await Assert.ThrowsAsync<AccountStoreUnavailableException>(() => f.Service.AcknowledgeAsync(SocialReceivedLikesPolicy.Version, true)); }
    [Fact]
    public async Task PositiveActionBindsServerOwnerAndCannotProjectForeignMatch()
    { var f = new Fixture(); var target = Guid.NewGuid(); var result = await f.Service.RecordPositiveAsync(target, Guid.NewGuid(), SocialReceivedLikesPolicy.Version); Assert.True(result.Success); Assert.False(result.MatchCreated); Assert.Equal(f.Owner, f.Repo.Owner); Assert.Equal(new SocialProfilePairKey(f.Owner, target), f.Repo.Pair); f.Repo.Result = SocialInterestTransactionResult.MatchEstablished(new SocialMatchEntity(Guid.NewGuid(), new(Guid.NewGuid(), Guid.NewGuid()), DateTime.UtcNow)); await Assert.ThrowsAsync<AccountStoreUnavailableException>(() => f.Service.RecordPositiveAsync(target, Guid.NewGuid(), SocialReceivedLikesPolicy.Version)); }
    [Fact]
    public async Task RepositoryUnavailabilityAndRevocationAreNotConvertedToEmptySuccess()
    { var f = new Fixture(); f.Repo.OnRead = () => throw new AccountStoreUnavailableException(); await Assert.ThrowsAsync<AccountStoreUnavailableException>(() => f.Service.ListAsync(20, null)); f.Repo.Result = new SocialInterestTransactionResult(false, false, null, SocialRelationshipState.Revoked); var result = await f.Service.RecordPositiveAsync(Guid.NewGuid(), Guid.NewGuid(), SocialReceivedLikesPolicy.Version); Assert.False(result.Success); Assert.False(result.MatchCreated); }
    private sealed class Fixture { internal Guid Owner = Guid.NewGuid(); internal User User = new(); internal Profiles Profiles; internal Repository Repo = new(); internal SocialReceivedLikesAccessService Service; internal Fixture() { Profiles = new(Owner); Service = new(Profiles, Repo, User); } }
    private sealed class User : ICurrentUser { public Guid? UserId { get; set; } = Guid.NewGuid(); public bool IsAuthenticated => UserId.HasValue; }
    private sealed class Profiles(Guid owner) : IPrivateProfileService { internal string Module = "social"; public Task<T> WithAuthorizedProfileAsync<T>(string module, Func<PrivateProfileDto, Task<T>> action, CancellationToken token) { Assert.Equal("social", module); return action(new(owner, Module, DateTimeOffset.UtcNow)); } public Task<PrivateProfileDto> GetAsync(string m, CancellationToken c = default) => throw new NotSupportedException(); public Task<PrivateProfileDto> CreateAsync(string m, CancellationToken c = default) => throw new NotSupportedException(); }
    private sealed class Repository : ISocialReceivedLikesRepository
    {
        internal int Calls; internal Guid Owner; internal SocialProfilePairKey? Pair; internal SocialRelationshipListAnchor? Before; internal Action? OnRead; internal IReadOnlyList<SocialRelationshipListEntry> Rows = []; internal SocialInterestDisclosureAcknowledgement Ack = new(Guid.NewGuid(), SocialReceivedLikesPolicy.Version, DateTime.UtcNow, Guid.NewGuid()); internal SocialInterestTransactionResult Result = SocialInterestTransactionResult.InterestRecorded(SocialRelationshipState.PendingUnilateral);
        public Task<SocialInterestDisclosureAcknowledgement> AcknowledgeAsync(Guid owner, string version, bool acknowledged, CancellationToken c = default) { Calls++; Owner = owner; return Task.FromResult(Ack); }
        public Task<SocialInterestTransactionResult> RecordDisclosablePositiveInterestAsync(SocialProfilePairKey pair, Guid actor, Guid ack, string version, CancellationToken c = default) { Calls++; Pair = pair; Owner = actor; return Task.FromResult(Result); }
        public Task<IReadOnlyList<SocialRelationshipListEntry>> ListReceivedLikesAsync(Guid owner, SocialRelationshipListAnchor? before, int size, CancellationToken c = default) { Calls++; Owner = owner; Before = before; OnRead?.Invoke(); return Task.FromResult(Rows); }
    }
}
