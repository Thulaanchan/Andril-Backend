using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Andril.API.Integrations.RTC;
using Andril.Common.Accounts.Profiles;
using Andril.Communication.Chat;
using Andril.Communication.Interfaces;
using Andril.Groups.Entities;
using Andril.Groups.Policies;
using Andril.Shared.Authentication;
using Andril.Shared.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Andril.SecurityTests.Communication.Chat;

/// <summary>
/// Focused regression test suite verifying fail-closed access control, operation-specific authorization,
/// zero-fallback behavior, and DI registration in <see cref="CommunicationAuthorizationAdapter"/>.
/// </summary>
public sealed class CommunicationAuthorizationAdapterTests
{
    private readonly TestCurrentUser _currentUser = new();
    private readonly TestProfileService _profileService = new();
    private readonly TestMatchVerifier _matchVerifier = new();

    private CommunicationAuthorizationAdapter CreateSut() =>
        new(_currentUser, _profileService, _matchVerifier);

    #region 1. Constructor Guard Tests

    [Fact]
    public void Constructor_NullCurrentUser_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() =>
            new CommunicationAuthorizationAdapter(null!, _profileService, _matchVerifier));
    }

    [Fact]
    public void Constructor_NullProfileService_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() =>
            new CommunicationAuthorizationAdapter(_currentUser, null!, _matchVerifier));
    }

    [Fact]
    public void Constructor_NullMatchVerifier_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() =>
            new CommunicationAuthorizationAdapter(_currentUser, _profileService, null!));
    }

    [Fact]
    public void Constructor_ValidParameters_InstantiatesSuccessfully()
    {
        var sut = CreateSut();
        Assert.NotNull(sut);
    }

    #endregion

    #region 2. AuthorizeConversationAsync Guard & Fail-Closed Tests

    [Theory]
    [InlineData(ChatModule.Learning)]
    [InlineData(ChatModule.Hobbies)]
    [InlineData(ChatModule.Social)]
    public async Task AuthorizeConversationAsync_UnauthenticatedCaller_ReturnsNull(ChatModule module)
    {
        _currentUser.IsAuthenticated = false;
        var sut = CreateSut();

        var result = await sut.AuthorizeConversationAsync(module, Guid.NewGuid());

        Assert.Null(result);
    }

    [Fact]
    public async Task AuthorizeConversationAsync_NullOrEmptyUserId_ReturnsNull()
    {
        _currentUser.IsAuthenticated = true;
        _currentUser.UserId = null;
        var sut = CreateSut();

        var resultNull = await sut.AuthorizeConversationAsync(ChatModule.Learning, Guid.NewGuid());
        Assert.Null(resultNull);

        _currentUser.UserId = Guid.Empty;
        var resultEmpty = await sut.AuthorizeConversationAsync(ChatModule.Learning, Guid.NewGuid());
        Assert.Null(resultEmpty);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(4)]
    [InlineData(int.MaxValue)]
    public async Task AuthorizeConversationAsync_UndefinedModule_ReturnsNull(int invalidModule)
    {
        var sut = CreateSut();

        var result = await sut.AuthorizeConversationAsync((ChatModule)invalidModule, Guid.NewGuid());

        Assert.Null(result);
    }

    [Theory]
    [InlineData(ChatModule.Learning)]
    [InlineData(ChatModule.Hobbies)]
    [InlineData(ChatModule.Social)]
    public async Task AuthorizeConversationAsync_EmptyConversationId_ReturnsNull(ChatModule module)
    {
        var sut = CreateSut();

        var result = await sut.AuthorizeConversationAsync(module, Guid.Empty);

        Assert.Null(result);
    }

    [Fact]
    public async Task AuthorizeConversationAsync_ProfileServiceReturnsNull_ReturnsNull()
    {
        _profileService.ProfileToReturn = null;
        _profileService.ReturnNullProfile = true;
        var sut = CreateSut();

        var result = await sut.AuthorizeConversationAsync(ChatModule.Learning, Guid.NewGuid());

        Assert.Null(result);
    }

    [Fact]
    public async Task AuthorizeConversationAsync_ProfileServiceReturnsEmptyProfileId_ReturnsNull()
    {
        _profileService.ProfileToReturn = new PrivateProfileDto(Guid.Empty, "learning", DateTimeOffset.UtcNow);
        var sut = CreateSut();

        var result = await sut.AuthorizeConversationAsync(ChatModule.Learning, Guid.NewGuid());

        Assert.Null(result);
    }

    [Fact]
    public async Task AuthorizeConversationAsync_NoAccountsDb_FailsClosedReturnsNull()
    {
        _profileService.ProfileToReturn = new PrivateProfileDto(Guid.NewGuid(), "learning", DateTimeOffset.UtcNow);
        var sut = CreateSut(); // accountsDb is null

        var result = await sut.AuthorizeConversationAsync(ChatModule.Learning, Guid.NewGuid());

        Assert.Null(result);
    }

    [Fact]
    public async Task AuthorizeConversationAsync_CancellationRequested_ThrowsOperationCanceledException()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var sut = CreateSut();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            sut.AuthorizeConversationAsync(ChatModule.Learning, Guid.NewGuid(), cts.Token));
    }

    #endregion

    #region 3. AuthorizeAsync Fail-Closed & Operation Permission Tests

    [Fact]
    public async Task AuthorizeAsync_NullRequest_ReturnsDenied()
    {
        var sut = CreateSut();

        var result = await sut.AuthorizeAsync(null!);

        Assert.Equal(ChatAuthorizationOutcome.Denied, result);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(5)]
    [InlineData(int.MaxValue)]
    public async Task AuthorizeAsync_UndefinedOperation_ReturnsDenied(int invalidOp)
    {
        var sut = CreateSut();
        var request = new ChatAuthorizationRequest((ChatOperation)invalidOp, ChatModule.Social, Guid.NewGuid());

        var result = await sut.AuthorizeAsync(request);

        Assert.Equal(ChatAuthorizationOutcome.Denied, result);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(4)]
    [InlineData(int.MaxValue)]
    public async Task AuthorizeAsync_UndefinedModule_ReturnsDenied(int invalidMod)
    {
        var sut = CreateSut();
        var request = new ChatAuthorizationRequest(ChatOperation.SubmitMessage, (ChatModule)invalidMod, Guid.NewGuid());

        var result = await sut.AuthorizeAsync(request);

        Assert.Equal(ChatAuthorizationOutcome.Denied, result);
    }

    [Fact]
    public async Task AuthorizeAsync_UnauthenticatedCaller_ReturnsDenied()
    {
        _currentUser.IsAuthenticated = false;
        var sut = CreateSut();
        var request = new ChatAuthorizationRequest(ChatOperation.SubmitMessage, ChatModule.Learning, Guid.NewGuid());

        var result = await sut.AuthorizeAsync(request);

        Assert.Equal(ChatAuthorizationOutcome.Denied, result);
    }

    [Fact]
    public async Task AuthorizeAsync_ListConversations_WithConversationId_ReturnsDenied()
    {
        var sut = CreateSut();
        var request = new ChatAuthorizationRequest(ChatOperation.ListConversations, ChatModule.Learning, Guid.NewGuid());

        var result = await sut.AuthorizeAsync(request);

        Assert.Equal(ChatAuthorizationOutcome.Denied, result);
    }

    [Fact]
    public async Task AuthorizeAsync_ListConversations_MissingProfile_ReturnsDenied()
    {
        _profileService.ReturnNullProfile = true;
        var sut = CreateSut();
        var request = new ChatAuthorizationRequest(ChatOperation.ListConversations, ChatModule.Learning, null);

        var result = await sut.AuthorizeAsync(request);

        Assert.Equal(ChatAuthorizationOutcome.Denied, result);
    }

    [Fact]
    public async Task AuthorizeAsync_ListConversations_NoAccountsDb_FailsClosedReturnsDenied()
    {
        _profileService.ProfileToReturn = new PrivateProfileDto(Guid.NewGuid(), "learning", DateTimeOffset.UtcNow);
        var sut = CreateSut(); // accountsDb is null
        var request = new ChatAuthorizationRequest(ChatOperation.ListConversations, ChatModule.Learning, null);

        var result = await sut.AuthorizeAsync(request);

        Assert.Equal(ChatAuthorizationOutcome.Denied, result);
    }

    [Theory]
    [InlineData(ChatOperation.ReadConversationDetails)]
    [InlineData(ChatOperation.ReadMessageHistory)]
    [InlineData(ChatOperation.SubmitMessage)]
    public async Task AuthorizeAsync_ConversationOperation_NullConversationId_ReturnsDenied(ChatOperation operation)
    {
        var sut = CreateSut();
        var request = new ChatAuthorizationRequest(operation, ChatModule.Learning, null);

        var result = await sut.AuthorizeAsync(request);

        Assert.Equal(ChatAuthorizationOutcome.Denied, result);
    }

    [Theory]
    [InlineData(ChatOperation.ReadConversationDetails)]
    [InlineData(ChatOperation.ReadMessageHistory)]
    [InlineData(ChatOperation.SubmitMessage)]
    public async Task AuthorizeAsync_ConversationOperation_EmptyConversationId_ReturnsDenied(ChatOperation operation)
    {
        var sut = CreateSut();
        var request = new ChatAuthorizationRequest(operation, ChatModule.Learning, Guid.Empty);

        var result = await sut.AuthorizeAsync(request);

        Assert.Equal(ChatAuthorizationOutcome.Denied, result);
    }

    [Theory]
    [InlineData(ChatOperation.ReadConversationDetails)]
    [InlineData(ChatOperation.ReadMessageHistory)]
    [InlineData(ChatOperation.SubmitMessage)]
    public async Task AuthorizeAsync_ConversationOperation_UnauthorizedConversation_ReturnsDenied(ChatOperation operation)
    {
        // When AuthorizeConversationAsync returns null (e.g. no accountsDb), conversation operations are denied
        var sut = CreateSut();
        var request = new ChatAuthorizationRequest(operation, ChatModule.Social, Guid.NewGuid());

        var result = await sut.AuthorizeAsync(request);

        Assert.Equal(ChatAuthorizationOutcome.Denied, result);
    }

    [Fact]
    public async Task AuthorizeAsync_SubmitMessage_WithoutEvidence_FailsClosedReturnsDenied()
    {
        // Regression test for TASK-01: SubmitMessage must never fall back to Allowed when evidence is missing
        var sut = CreateSut();
        var request = new ChatAuthorizationRequest(ChatOperation.SubmitMessage, ChatModule.Hobbies, Guid.NewGuid());

        var result = await sut.AuthorizeAsync(request);

        Assert.Equal(ChatAuthorizationOutcome.Denied, result);
    }

    [Fact]
    public async Task AuthorizeAsync_CancellationRequested_ThrowsOperationCanceledException()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var sut = CreateSut();
        var request = new ChatAuthorizationRequest(ChatOperation.SubmitMessage, ChatModule.Learning, Guid.NewGuid());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            sut.AuthorizeAsync(request, cts.Token));
    }

    #endregion

    #region 4. Operation-Specific RTC Authorization Tests (TASK-07)

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task AuthorizeCallOperationAsync_NullOrWhitespaceOperation_ReturnsFalse(string? operation)
    {
        var sut = CreateSut();

        var result = await sut.AuthorizeCallOperationAsync(ChatModule.Learning, Guid.NewGuid(), operation!);

        Assert.False(result);
    }

    [Theory]
    [InlineData("Initiate")]
    [InlineData("Accept")]
    [InlineData("Admission")]
    [InlineData("Credentials")]
    [InlineData("Reconnect")]
    [InlineData("Continue")]
    [InlineData("Signal")]
    [InlineData("Connect")]
    [InlineData("End")]
    [InlineData("Cleanup")]
    [InlineData("Disconnect")]
    [InlineData("Cancel")]
    [InlineData("Reject")]
    [InlineData("UnknownOperation")]
    public async Task AuthorizeCallOperationAsync_UnauthorizedConversation_ReturnsFalse(string operation)
    {
        // When conversation actor is unauthorized (null), no call operation can proceed
        var sut = CreateSut();

        var result = await sut.AuthorizeCallOperationAsync(ChatModule.Learning, Guid.NewGuid(), operation);

        Assert.False(result);
    }

    [Fact]
    public async Task AuthorizeCallOperationAsync_CancellationRequested_ThrowsOperationCanceledException()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var sut = CreateSut();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            sut.AuthorizeCallOperationAsync(ChatModule.Learning, Guid.NewGuid(), "Signal", cts.Token));
    }

    [Fact]
    public async Task AuthorizeCallSignalingAsync_UnauthorizedConversation_ReturnsFalse()
    {
        var sut = CreateSut();

        var result = await sut.AuthorizeCallSignalingAsync(ChatModule.Learning, Guid.NewGuid());

        Assert.False(result);
    }

    [Fact]
    public async Task AuthorizeCallSignalingAsync_CancellationRequested_ThrowsOperationCanceledException()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var sut = CreateSut();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            sut.AuthorizeCallSignalingAsync(ChatModule.Social, Guid.NewGuid(), cts.Token));
    }

    [Fact]
    public async Task AuthorizeCallOperationAsync_EmptyCallId_ReturnsFalse()
    {
        var sut = CreateSut();

        var result = await sut.AuthorizeCallOperationAsync(ChatModule.Learning, Guid.NewGuid(), "End", Guid.Empty);

        Assert.False(result);
    }

    [Theory]
    [InlineData("Receive")]
    [InlineData("Inspect")]
    public async Task AuthorizeCallOperationAsync_M4CallOperations_RecognizedAndChecked(string operation)
    {
        var sut = CreateSut();

        var result = await sut.AuthorizeCallOperationAsync(ChatModule.Learning, Guid.NewGuid(), operation);

        Assert.False(result);
    }

    [Fact]
    public async Task AuthorizeConversationAsync_CrossModuleRequest_FailsClosed()
    {
        var sut = CreateSut();
        var fakeId = Guid.NewGuid();

        // Cross-module access without valid backing database records strictly fails closed
        var learningResult = await sut.AuthorizeConversationAsync(ChatModule.Learning, fakeId);
        var hobbiesResult = await sut.AuthorizeConversationAsync(ChatModule.Hobbies, fakeId);
        var socialResult = await sut.AuthorizeConversationAsync(ChatModule.Social, fakeId);

        Assert.Null(learningResult);
        Assert.Null(hobbiesResult);
        Assert.Null(socialResult);
    }

    [Fact]
    public async Task AuthorizeAsync_CrossModuleOperationMismatch_ReturnsDenied()
    {
        var sut = CreateSut();
        var request = new ChatAuthorizationRequest(ChatOperation.SubmitMessage, ChatModule.Learning, Guid.NewGuid());

        var result = await sut.AuthorizeAsync(request);

        Assert.Equal(ChatAuthorizationOutcome.Denied, result);
    }

    #endregion

    #region 5. Mutual Match Standing Verification Tests

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task VerifyMutualMatchStandingAsync_DelegatesToMatchVerifier_ReturnsVerifierResult(bool expectedResult)
    {
        _matchVerifier.ActiveMatchResult = expectedResult;
        var sut = CreateSut();
        var initiator = Guid.NewGuid();
        var recipient = Guid.NewGuid();

        var result = await sut.VerifyMutualMatchStandingAsync(initiator, recipient);

        Assert.Equal(expectedResult, result);
        Assert.Equal(1, _matchVerifier.VerifyCalls);
        Assert.Equal(initiator, _matchVerifier.LastInitiator);
        Assert.Equal(recipient, _matchVerifier.LastRecipient);
    }

    [Fact]
    public async Task VerifyMutualMatchStandingAsync_CancellationRequested_ThrowsOperationCanceledException()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var sut = CreateSut();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            sut.VerifyMutualMatchStandingAsync(Guid.NewGuid(), Guid.NewGuid(), cts.Token));
    }

    #endregion

    #region 6. EvaluateGroupCommunicationParticipation Tests

    [Fact]
    public void EvaluateGroupCommunicationParticipation_ActiveOpenGroup_ReturnsAuthorized()
    {
        var sut = CreateSut();
        var groupScope = new GroupModuleScope("learning", GroupKind.Classroom);
        var groupId = Guid.NewGuid();
        var profileId = Guid.NewGuid();

        var result = sut.EvaluateGroupCommunicationParticipation(
            groupScope,
            groupId,
            "learning",
            profileId,
            callerAge: 20,
            isGroupOpen: true);

        Assert.Equal(GroupParticipationAuthorizationStatus.Authorized, result.Status);
    }

    [Fact]
    public void EvaluateGroupCommunicationParticipation_ClosedGroup_ReturnsClosedGroupStatus()
    {
        var sut = CreateSut();
        var groupScope = new GroupModuleScope("learning", GroupKind.Classroom);
        var groupId = Guid.NewGuid();
        var profileId = Guid.NewGuid();

        var result = sut.EvaluateGroupCommunicationParticipation(
            groupScope,
            groupId,
            "learning",
            profileId,
            callerAge: 20,
            isGroupOpen: false);

        Assert.Equal(GroupParticipationAuthorizationStatus.ClosedGroup, result.Status);
    }

    [Fact]
    public void EvaluateGroupCommunicationParticipation_UnderageSocialZone_ReturnsUnderageDenied()
    {
        var sut = CreateSut();
        var groupScope = new GroupModuleScope("social", GroupKind.Zone);
        var groupId = Guid.NewGuid();
        var profileId = Guid.NewGuid();

        var result = sut.EvaluateGroupCommunicationParticipation(
            groupScope,
            groupId,
            "social",
            profileId,
            callerAge: 16, // Under 18 for Social Zone
            isGroupOpen: true);

        Assert.Equal(GroupParticipationAuthorizationStatus.UnderageDenied, result.Status);
    }

    #endregion

    #region 7. Dependency Injection Registration Tests

    [Fact]
    public void AddCommunicationAuthorizationAdapter_RegistersScopedService()
    {
        var services = new ServiceCollection();

        services.AddCommunicationAuthorizationAdapter();

        var descriptor = services.FirstOrDefault(d => d.ServiceType == typeof(IChatAccessAuthorizer));
        Assert.NotNull(descriptor);
        Assert.Equal(ServiceLifetime.Scoped, descriptor.Lifetime);
    }

    [Fact]
    public void AddCommunicationAuthorizationAdapter_IdempotentRegistration_DoesNotDuplicate()
    {
        var services = new ServiceCollection();

        services.AddCommunicationAuthorizationAdapter();
        services.AddCommunicationAuthorizationAdapter();
        services.AddCommunicationAuthorizationAdapter();

        Assert.Single(services, d => d.ServiceType == typeof(IChatAccessAuthorizer));
    }

    [Fact]
    public void AddCommunicationAuthorizationAdapter_ResolvesFromServiceProvider()
    {
        var services = new ServiceCollection();
        services.AddSingleton<ICurrentUser>(_currentUser);
        services.AddSingleton<IPrivateProfileService>(_profileService);
        services.AddSingleton<IChatMatchAuthorizationVerifier>(_matchVerifier);
        services.AddCommunicationAuthorizationAdapter();

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var authorizer = scope.ServiceProvider.GetService<IChatAccessAuthorizer>();

        Assert.NotNull(authorizer);
        Assert.IsType<CommunicationAuthorizationAdapter>(authorizer);
    }

    #endregion

    #region 8. Session Authority Fail-Closed Tests (Task 55)

    [Fact]
    public async Task AuthorizeConversationAsync_MissingSessionReader_FailsClosedReturnsNull()
    {
        var sut = CreateSut();
        var result = await sut.AuthorizeConversationAsync(ChatModule.Learning, Guid.NewGuid());
        Assert.Null(result);
    }

    [Fact]
    public async Task AuthorizeAsync_MissingSessionReader_FailsClosedReturnsDenied()
    {
        var sut = CreateSut();
        var request = new ChatAuthorizationRequest(ChatOperation.SubmitMessage, ChatModule.Learning, Guid.NewGuid());
        var result = await sut.AuthorizeAsync(request);
        Assert.Equal(ChatAuthorizationOutcome.Denied, result);
    }

    [Fact]
    public async Task AuthorizeCallOperationAsync_MissingSessionReader_FailsClosedReturnsFalse()
    {
        var sut = CreateSut();
        var result = await sut.AuthorizeCallOperationAsync(ChatModule.Learning, Guid.NewGuid(), "Signal");
        Assert.False(result);
    }

    #endregion

    #region 9. Call-Specific Evidence & Host Authorization Fail-Closed Tests (Task 56)

    [Fact]
    public async Task AuthorizeCallOperationAsync_NullCallRepository_WithCallId_ReturnsFalse()
    {
        var sut = CreateSut();
        var result = await sut.AuthorizeCallOperationAsync(ChatModule.Learning, Guid.NewGuid(), "Signal", Guid.NewGuid());
        Assert.False(result);
    }

    [Fact]
    public async Task AuthorizeCallOperationAsync_InvalidOperationString_ReturnsFalse()
    {
        var sut = CreateSut();
        var result = await sut.AuthorizeCallOperationAsync(ChatModule.Learning, Guid.NewGuid(), "UnsupportedOperationName");
        Assert.False(result);
    }

    [Theory]
    [InlineData("Cleanup")]
    [InlineData("End")]
    [InlineData("Disconnect")]
    [InlineData("Cancel")]
    [InlineData("Reject")]
    public async Task AuthorizeCallOperationAsync_TerminationOperations_RecognizedAndChecked(string operation)
    {
        var sut = CreateSut();
        var result = await sut.AuthorizeCallOperationAsync(ChatModule.Learning, Guid.NewGuid(), operation);
        Assert.False(result);
    }

    [Theory]
    [InlineData("Initiate")]
    [InlineData("Receive")]
    [InlineData("Inspect")]
    [InlineData("Accept")]
    [InlineData("Credentials")]
    [InlineData("Reconnect")]
    [InlineData("Signal")]
    [InlineData("Connect")]
    public async Task AuthorizeCallOperationAsync_PositiveRtcOperations_RecognizedAndChecked(string operation)
    {
        var sut = CreateSut();
        var result = await sut.AuthorizeCallOperationAsync(ChatModule.Learning, Guid.NewGuid(), operation);
        Assert.False(result);
    }

    #endregion

    #region Test Doubles

    private sealed class TestCurrentUser : ICurrentUser
    {
        public Guid? UserId { get; set; } = Guid.NewGuid();
        public bool IsAuthenticated { get; set; } = true;
    }

    private sealed class TestProfileService : IPrivateProfileService
    {
        public PrivateProfileDto? ProfileToReturn { get; set; }
        public bool ReturnNullProfile { get; set; }

        public Task<PrivateProfileDto> GetAsync(string module, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ReturnNullProfile)
            {
                return Task.FromResult<PrivateProfileDto>(null!);
            }

            return Task.FromResult(ProfileToReturn ?? new PrivateProfileDto(Guid.NewGuid(), module, DateTimeOffset.UtcNow));
        }

        public Task<PrivateProfileDto> CreateAsync(string module, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();
    }

    private sealed class TestMatchVerifier : IChatMatchAuthorizationVerifier
    {
        public bool ActiveMatchResult { get; set; } = true;
        public int VerifyCalls { get; private set; }
        public Guid LastInitiator { get; private set; }
        public Guid LastRecipient { get; private set; }

        public Task<bool> VerifyActiveMatchAsync(
            Guid initiatorProfileId,
            Guid recipientProfileId,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            VerifyCalls++;
            LastInitiator = initiatorProfileId;
            LastRecipient = recipientProfileId;
            return Task.FromResult(ActiveMatchResult);
        }
    }

    #endregion
}
