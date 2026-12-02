using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Andril.AI.ChatBox;
using Andril.AI.DTOs;
using Andril.AI.Interfaces;
using Andril.AI.Services;
using Andril.API.Extensions;
using Andril.API.Integrations.Learning;
using Andril.Learning.Activities;
using Andril.Learning.Interfaces;
using Andril.Learning.Progress;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace Andril.SecurityTests.Learning;

public sealed class WorkstreamCLearningRuntimeTests
{
    private sealed class FakePrivacyGate : IAiPrivacyNoticeGate
    {
        public AiPrivacyNoticeGateOutcome Outcome { get; set; } = AiPrivacyNoticeGateOutcome.Satisfied;
        public Task<AiPrivacyNoticeGateOutcome> EvaluateAsync(AiAuthorizedActor actor, CancellationToken cancellationToken = default) =>
            Task.FromResult(Outcome);
    }

    private sealed class FakeActorAuth : IAiActorAuthorization
    {
        public AiAuthorizedActor? Actor { get; set; } = new(Guid.NewGuid(), Guid.NewGuid(), AiModule.Learning);
        public Task<AiAuthorizedActor?> GetAuthorizedActorAsync(AiModule module, CancellationToken cancellationToken = default) =>
            Task.FromResult(Actor);
    }

    private sealed class FakeAcknowledgements : IAiPrivacyAcknowledgementRepository
    {
        public Task<AiAcknowledgementResult> ReadAsync(AiAuthorizedActor actor, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AiAcknowledgementResult(AiAcknowledgementOutcome.Available,
                new("v1", true, new(Guid.NewGuid(), 1))));
        public Task<AiAcknowledgementResult> AcknowledgeAsync(AiAuthorizedActor actor, string reviewedPolicyVersion, Guid operationId,
            AiAcknowledgementRevision? expectedRevision, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AiAcknowledgementResult(AiAcknowledgementOutcome.Saved,
                new(reviewedPolicyVersion, true, new(Guid.NewGuid(), 1))));
        public Task<AiAcknowledgementResult> RevokeAsync(AiAuthorizedActor actor, Guid operationId,
            AiAcknowledgementRevision? expectedRevision, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AiAcknowledgementResult(AiAcknowledgementOutcome.Saved,
                new("v1", false, new(Guid.NewGuid(), 2))));
    }

    private sealed class FakeJournal : IAiDispatchOperationRepository
    {
        public Task<AiDispatchJournalResult> PrepareAsync(AiAuthorizedActor actor, Guid operationId,
            AiAcknowledgementRevision reviewedAcknowledgement, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AiDispatchJournalResult(AiDispatchJournalOutcome.Saved));
        public Task<AiDispatchJournalResult> ClaimAsync(AiAuthorizedActor actor, Guid operationId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AiDispatchJournalResult(AiDispatchJournalOutcome.Saved));
        public Task<AiDispatchJournalResult> ValidateForReleaseAsync(AiAuthorizedActor actor, Guid operationId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AiDispatchJournalResult(AiDispatchJournalOutcome.Saved));
        public Task<AiDispatchJournalResult> CancelAsync(AiAuthorizedActor actor, Guid operationId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AiDispatchJournalResult(AiDispatchJournalOutcome.Saved));
        public Task<AiDispatchJournalResult> MarkIndeterminateAsync(AiAuthorizedActor actor, Guid operationId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AiDispatchJournalResult(AiDispatchJournalOutcome.Saved));
        public Task<AiDispatchJournalResult> ReconcileAsync(AiAuthorizedActor actor, Guid operationId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AiDispatchJournalResult(AiDispatchJournalOutcome.Saved));
        public Task<AiDispatchJournalResult> CompleteConversationResultAsync(AiAuthorizedActor actor, Guid operationId,
            Guid conversationId, string assistantText, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AiDispatchJournalResult(AiDispatchJournalOutcome.Saved));
    }

    private sealed class FakeConversations : IAiConversationRepository
    {
        public Task<AiStoredConversation> CreateWithUserMessageAsync(AiAuthorizedActor actor, Guid operationId,
            string validatedUserText, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AiStoredConversation(Guid.NewGuid(), actor.UserId, actor.ModuleProfileId,
                AiModule.Learning, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(14)));
        public Task<AiStoredConversation?> FindAsync(AiAuthorizedActor actor, Guid conversationId, CancellationToken cancellationToken = default) =>
            Task.FromResult<AiStoredConversation?>(new(conversationId, actor.UserId, actor.ModuleProfileId,
                AiModule.Learning, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(14)));
        public Task<IReadOnlyList<AiStoredConversation>> ListAsync(AiAuthorizedActor actor, int limit, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiStoredConversation>>([]);
        public Task<IReadOnlyList<AiStoredAiMessage>> ReadRecentMessagesAsync(AiAuthorizedActor actor, Guid conversationId, int limit, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiStoredAiMessage>>([]);
        public Task<AiStoredAiMessage> AppendUserMessageAsync(AiAuthorizedActor actor, Guid conversationId, Guid operationId,
            string validatedUserText, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AiStoredAiMessage(Guid.NewGuid(), conversationId, AiStoredMessageRole.User, validatedUserText, DateTimeOffset.UtcNow));
        public Task<AiStoredAiMessage> AppendAssistantMessageAsync(AiAuthorizedActor actor, Guid conversationId, Guid operationId,
            string assistantText, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AiStoredAiMessage(Guid.NewGuid(), conversationId, AiStoredMessageRole.Assistant, assistantText, DateTimeOffset.UtcNow));
        public Task DeleteAsync(AiAuthorizedActor actor, Guid conversationId, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class FakeAuth(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() =>
            Task.FromResult(Request.Headers.ContainsKey("Authorization")
                ? AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", Guid.NewGuid().ToString("D"))], Scheme.Name)), Scheme.Name))
                : AuthenticateResult.NoResult());
    }

    private sealed class DummyOwnerBoundary : ICurrentLearningOwnerBoundary
    {
        public Task<T?> WithCurrentOwnerAsync<T>(Func<CurrentLearningOwner, CancellationToken, Task<T?>> read,
            CancellationToken cancellationToken = default, Guid? expectedAccountId = null) where T : class =>
            Task.FromResult<T?>(null);
    }

    [Fact]
    public void DefaultConfigurationRegistersNoCircleOrLearningAiRuntime()
    {
        var services = new ServiceCollection();
        var empty = new ConfigurationBuilder().Build();
        services.AddVerifiedLearningOwnerActivities(empty);
        services.AddVerifiedLearningAiRuntime(empty);
        Assert.Empty(services);
    }

    [Fact]
    public void CircleActivitiesRequireRestrictedRoleAndSharedGroupsLearningConfig()
    {
        var services = new ServiceCollection();
        var missingRole = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Learning:CircleActivities:Enabled"] = "true",
            ["SharedGroups:EnablePersistence"] = "true",
            ["SharedGroups:EnableLearning"] = "true"
        }).Build();
        Assert.Throws<InvalidOperationException>(() => services.AddVerifiedLearningOwnerActivities(missingRole));

        var missingSharedGroups = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Learning:CircleActivities:Enabled"] = "true",
            ["Learning:CircleActivities:RuntimeRole"] = "learning_circle_role",
            ["SharedGroups:EnablePersistence"] = "false",
            ["SharedGroups:EnableLearning"] = "true"
        }).Build();
        Assert.Throws<InvalidOperationException>(() => services.AddVerifiedLearningOwnerActivities(missingSharedGroups));

        var valid = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Learning:CircleActivities:Enabled"] = "true",
            ["Learning:CircleActivities:RuntimeRole"] = "learning_circle_role",
            ["SharedGroups:EnablePersistence"] = "true",
            ["SharedGroups:EnableLearning"] = "true"
        }).Build();
        services.AddVerifiedLearningOwnerActivities(valid);
        Assert.Contains(services, d => d.ServiceType == typeof(ILearningActivitiesRepository));
    }

    [Fact]
    public void LearningAiRuntimeRequiresRoleAndNonDenyPrivacyGate()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Learning:AiRuntime:Enabled"] = "true",
            ["Learning:AiRuntime:RuntimeRole"] = "learning_ai_role"
        }).Build();

        var missingGate = new ServiceCollection();
        Assert.Throws<InvalidOperationException>(() => missingGate.AddVerifiedLearningAiRuntime(config));

        var denyGateServices = new ServiceCollection();
        denyGateServices.AddSingleton<IAiPrivacyNoticeGate>(new Andril.API.Integrations.AI.DenyAllAiPrivacyNoticeGate());
        denyGateServices.AddSingleton<IAiPrivacyAcknowledgementRepository>(new FakeAcknowledgements());
        denyGateServices.AddSingleton<IAiDispatchOperationRepository>(new FakeJournal());
        denyGateServices.AddSingleton<IAiConversationRepository>(new FakeConversations());
        denyGateServices.AddVerifiedLearningAiRuntime(config);
        using var sp = denyGateServices.BuildServiceProvider();
        Assert.Throws<InvalidOperationException>(() => sp.GetRequiredService<AiCoordinatedConversationResultService>());
    }

    [Fact]
    public async Task LearningAiRuntime_EnforcesStrict500CharLimitForAllTiers_AndFailsClosedWithoutLlmProvider()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Learning:AiRuntime:Enabled"] = "true",
            ["Learning:AiRuntime:RuntimeRole"] = "learning_ai_role"
        });
        builder.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, FakeAuth>("test", _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton<IAiPrivacyNoticeGate>(new FakePrivacyGate());
        builder.Services.AddSingleton<IAiActorAuthorization>(new FakeActorAuth());
        builder.Services.AddSingleton<IAiPrivacyAcknowledgementRepository>(new FakeAcknowledgements());
        builder.Services.AddSingleton<IAiDispatchOperationRepository>(new FakeJournal());
        builder.Services.AddSingleton<IAiConversationRepository>(new FakeConversations());
        builder.Services.AddVerifiedLearningAiRuntime(builder.Configuration);

        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapVerifiedLearningAiRuntime();
        await app.StartAsync();

        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", "synthetic");
        var convId = Guid.NewGuid();

        // 501 chars must return 400 BadRequest before dispatch (applies uniformly regardless of Free/Premium).
        var overLimit = await client.PostAsJsonAsync(
            $"/api/v1/ai/learning/conversations/{convId:D}/messages",
            new AiChatSubmissionRequest(Guid.NewGuid(), new string('a', 501)));
        Assert.Equal(HttpStatusCode.BadRequest, overLimit.StatusCode);

        // 500 chars is syntactically valid and proceeds to coordinated dispatch, which fails closed (503) without external LLM provider.
        var validLength = await client.PostAsJsonAsync(
            $"/api/v1/ai/learning/conversations/{convId:D}/messages",
            new AiChatSubmissionRequest(Guid.NewGuid(), new string('a', 500)));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, validLength.StatusCode);
    }

    [Fact]
    public async Task LearningXpAuthority_RemainsUnconfiguredForClientOrCrossCurrencyConversions()
    {
        var authority = new CurrentLearningXpReadAuthority(new DummyOwnerBoundary());
        var policy = await authority.ReadCurrentPolicyAsync();
        Assert.NotNull(policy);
        Assert.False(policy!.IsConfigured);
        var scope = new LearningSetupScope(Guid.NewGuid(), Guid.NewGuid());
        Assert.Null(await authority.ResolveAwardAsync(scope, new("coins_conversion", Guid.NewGuid())));
        Assert.Null(await authority.ResolveAwardAsync(scope, new("flight_points_conversion", Guid.NewGuid())));
        Assert.False(await authority.RevalidateAwardAsync(scope,
            new(scope.AccountId, scope.LearningProfileId, new("synthetic", Guid.NewGuid()), 10, "v1", "e1")));
    }
}
