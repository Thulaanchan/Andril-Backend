using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Andril.AI.ChatBox;
using Andril.AI.DTOs;
using Andril.AI.Interfaces;
using Andril.AI.Policies;
using Andril.AI.Providers;
using Andril.API.Integrations.AI;
using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Andril.SecurityTests.AI;

/// <summary>
/// Security and limit-contract acceptance tests for <see cref="SocialContextualRecommendationGenerator"/>:
/// mandatory M1/M2/M6/consent boundary fail-closed checks, pending-consent requirement,
/// and approved 500-text-element input boundary with Unicode/grapheme preservation.
/// </summary>
public sealed class SocialContextualAiGeneratorSecurityTests
{
    private static readonly DbContextOptions<AccountsDbContext> AccountsOptions =
        new DbContextOptionsBuilder<AccountsDbContext>().UseNpgsql("Host=localhost;Database=andril_test_accounts").Options;

    private static readonly DbContextOptions<SocialDbContext> SocialOptions =
        new DbContextOptionsBuilder<SocialDbContext>().UseNpgsql("Host=localhost;Database=andril_test_social").Options;

    private static readonly AiAuthorizedActor SocialActor =
        new(Guid.NewGuid(), Guid.NewGuid(), AiModule.Social);

    private static readonly AiConsentPurpose SelfPurpose =
        new("social-icebreaker", "v1", "self");

    [Fact]
    public void InputLimitContract_UsesMaxUserTextElements_IndependentlyOfMaxOutputTokens()
    {
        Assert.Equal(AiOperationPolicy.MaxTextElements, AiPrototypeLimits.MaxUserTextElements);
        Assert.Equal(AiPrototypeLimits.MaxUserTextElements, SocialContextualRecommendationGenerator.MaxInputTextElements);
    }

    [Fact]
    public void BoundTextElements_PreservesSurrogatePairsAndGraphemesAtBoundary()
    {
        const string emojiCluster = "👍🏽";
        var fiveHundredClusters = string.Concat(Enumerable.Repeat(emojiCluster, 500));
        var fiveHundredAndOneClusters = string.Concat(Enumerable.Repeat(emojiCluster, 501));

        var atBoundary = SocialContextualRecommendationGenerator.BoundTextElements(
            fiveHundredClusters, SocialContextualRecommendationGenerator.MaxInputTextElements);
        var overBoundary = SocialContextualRecommendationGenerator.BoundTextElements(
            fiveHundredAndOneClusters, SocialContextualRecommendationGenerator.MaxInputTextElements);

        Assert.Equal(fiveHundredClusters, atBoundary);
        Assert.Equal(500, new StringInfo(atBoundary).LengthInTextElements);
        Assert.Equal(500, new StringInfo(overBoundary).LengthInTextElements);
        Assert.Equal(fiveHundredClusters, overBoundary);
        Assert.False(char.IsHighSurrogate(overBoundary[^1]));
    }

    [Fact]
    public void BuildBoundedPrompt_CapsCombinedPromptAt500TextElements_WithoutSplittingGraphemes()
    {
        var emojiContext = string.Concat(Enumerable.Repeat("👋🏼", 500));

        var bounded = SocialContextualRecommendationGenerator.BuildBoundedPrompt(SelfPurpose, emojiContext);

        Assert.Equal(SocialContextualRecommendationGenerator.MaxInputTextElements, new StringInfo(bounded).LengthInTextElements);
        Assert.False(char.IsHighSurrogate(bounded[^1]));
    }

    [Theory]
    [InlineData("consentRepository")]
    [InlineData("dispatchBoundary")]
    [InlineData("safetyGateway")]
    [InlineData("acknowledgementRepository")]
    public void Constructor_MissingMandatoryAuthority_ThrowsArgumentNullException(string missingParam)
    {
        var consentRepo = missingParam == "consentRepository" ? null! : new StubConsentRepository();
        var dispatchBoundary = missingParam == "dispatchBoundary" ? null! : new StubDispatchBoundary();
        var safetyGateway = missingParam == "safetyGateway" ? null! : new StubSafetyGateway();
        var ackRepo = missingParam == "acknowledgementRepository" ? null! : new StubAcknowledgementRepository();

        var ex = Assert.Throws<ArgumentNullException>(() => new SocialContextualRecommendationGenerator(
            AccountsOptions,
            SocialOptions,
            new StubResponseProvider(),
            consentRepo,
            dispatchBoundary,
            safetyGateway,
            ackRepo));

        Assert.Equal(missingParam, ex.ParamName);
    }

    [Fact]
    public async Task PurposeOnlyOverload_AlwaysDenied_WithoutDirectProviderInvocation()
    {
        var provider = new StubResponseProvider();
        var generator = CreateGenerator(provider);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            generator.GenerateRecommendationAsync(AiModule.Social, SocialActor, SelfPurpose));

        Assert.False(provider.Called);
    }

    [Fact]
    public async Task PendingOverload_RejectsNonSocialModuleMismatchedActorOrEmptyBindings()
    {
        var provider = new StubResponseProvider();
        var generator = CreateGenerator(provider);
        var validOp = new AiOperationReference(SocialActor, Guid.NewGuid(), Guid.NewGuid());
        var validRef = new AiConsentReference(validOp, SelfPurpose, Guid.NewGuid(), Guid.NewGuid());
        var validPending = new AiConsentPendingReference(validRef, Guid.NewGuid(), Guid.NewGuid());

        // Non-Social module rejected
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            generator.GenerateRecommendationAsync(AiModule.Learning, SocialActor, validPending));

        // Mismatched actor rejected
        var otherActor = new AiAuthorizedActor(Guid.NewGuid(), Guid.NewGuid(), AiModule.Social);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            generator.GenerateRecommendationAsync(AiModule.Social, otherActor, validPending));

        // Empty consent revision rejected
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            generator.GenerateRecommendationAsync(AiModule.Social, SocialActor, validPending with { ConsentRevision = Guid.Empty }));

        // Empty attempt ID rejected
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            generator.GenerateRecommendationAsync(AiModule.Social, SocialActor, validPending with { AttemptId = Guid.Empty }));

        Assert.False(provider.Called);
    }

    [Fact]
    public async Task SharedOpenAiBoundaryCannotDispatchSocialWithOnlyNoticeAndConfiguredTransport()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new System.Collections.Generic.Dictionary<string,string?>
        {
            ["Ai:Provider:Enabled"]="true",
            ["Ai:Provider:ApiKey"]="synthetic-only-never-real",
            ["Social:ContextualAi:Enabled"]="true"
        }).Build();
        Assert.True(AiProviderReadinessInspector.Inspect(config).Configured);
        var boundary = new OpenAiResponsesDispatchBoundary(config,new SatisfiedPrivacyGate());
        var operation = new AiOperationReference(SocialActor,Guid.NewGuid(),Guid.NewGuid());
        var reference = new AiConsentReference(operation,SelfPurpose,Guid.NewGuid(),Guid.NewGuid());
        var pending = new AiConsentPendingReference(reference,Guid.NewGuid(),Guid.NewGuid());
        var binding = new AiProviderDispatchBinding(SocialActor,operation.OperationId,
            new AiAcknowledgementRevision(Guid.NewGuid(),1));
        var calls=0;
        Task Invoke(CancellationToken token) { calls++; return Task.CompletedTask; }

        Assert.Equal(AiProviderDispatchOutcome.Denied,(await boundary.DispatchAsync(binding,Invoke)).Outcome);
        Assert.Equal(AiProviderDispatchOutcome.Unavailable,
            (await boundary.DispatchContextualAsync(binding,pending,Invoke)).Outcome);
        Assert.Equal(0,calls);

        // Preserve the shared M1 Learning execution contract.
        var learning = binding with { Actor = SocialActor with { Module=AiModule.Learning } };
        Assert.Equal(AiProviderDispatchOutcome.Sent,(await boundary.DispatchAsync(learning,Invoke)).Outcome);
        Assert.Equal(1,calls);
    }

    [Fact]
    public async Task SocialContextualAiDispatchBoundary_And_OpenAiGenerator_HandleSuccessTimeoutRateLimitMalformedAndRevokedConsent()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new System.Collections.Generic.Dictionary<string, string?>
        {
            ["Ai:Provider:Enabled"] = "true",
            ["Ai:Provider:Provider"] = "OpenAiResponses",
            ["Ai:Provider:ApiKey"] = "sk_test_synthetic_valid_key_value_012345",
            ["Social:ContextualAi:Enabled"] = "true"
        }).Build();
        var operation = new AiOperationReference(SocialActor, Guid.NewGuid(), Guid.NewGuid());
        var reference = new AiConsentReference(operation, SelfPurpose, Guid.NewGuid(), Guid.NewGuid());
        var pending = new AiConsentPendingReference(reference, Guid.NewGuid(), Guid.NewGuid());
        var privacyGate = new MutablePrivacyGate { Outcome = AiPrivacyNoticeGateOutcome.Satisfied };
        var consentRepo = new ConfigurableConsentRepository
        {
            Lifecycle = new AiConsentLifecycle(operation, reference.SessionEpoch, reference.ModuleEpoch, DateTimeOffset.UtcNow, true, true, true, true),
            PendingOutcome = AiConsentOutcome.ContinuationVerified
        };
        var boundary = new SocialContextualAiDispatchBoundary(config, privacyGate, consentRepo);
        var handler = new SyntheticOpenAiHandler();
        var generator = new OpenAiSocialContextualRecommendationGenerator(boundary, new SyntheticHttpClientFactory(handler), config);

        // 1. Success (200 output_text)
        handler.NextAction = () => new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new System.Net.Http.StringContent("""{"output_text":"Ask about their favorite weekend hike."}""", System.Text.Encoding.UTF8, "application/json")
        };
        var text = await generator.GenerateRecommendationAsync(AiModule.Social, SocialActor, pending);
        Assert.Equal("Ask about their favorite weekend hike.", text);
        Assert.Equal(1, handler.CallCount);
        Assert.Equal("Bearer", handler.LastAuthScheme);
        Assert.Contains("\"store\":false", handler.LastBody, StringComparison.Ordinal);

        // 2. Cross-module / unacknowledged privacy / revoked consent -> denied without calling OpenAI
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            generator.GenerateRecommendationAsync(AiModule.Learning, SocialActor, pending));
        privacyGate.Outcome = AiPrivacyNoticeGateOutcome.NoticeRequired;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            generator.GenerateRecommendationAsync(AiModule.Social, SocialActor, pending));
        privacyGate.Outcome = AiPrivacyNoticeGateOutcome.Satisfied;
        consentRepo.PendingOutcome = AiConsentOutcome.Revoked;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            generator.GenerateRecommendationAsync(AiModule.Social, SocialActor, pending));
        Assert.Equal(1, handler.CallCount);
        consentRepo.PendingOutcome = AiConsentOutcome.ContinuationVerified;

        // 3. Rate limit (429) -> explicit failure
        handler.NextAction = () => new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests);
        var rateEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            generator.GenerateRecommendationAsync(AiModule.Social, SocialActor, pending));
        Assert.Contains("rate limit", rateEx.Message, StringComparison.OrdinalIgnoreCase);

        // 4. Timeout (TaskCanceledException while caller token active) -> explicit failure
        handler.NextAction = () => throw new TaskCanceledException("Simulated HTTP client timeout");
        var timeoutEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            generator.GenerateRecommendationAsync(AiModule.Social, SocialActor, pending));
        Assert.Contains("timed out", timeoutEx.Message, StringComparison.OrdinalIgnoreCase);

        // 5. Malformed JSON -> explicit failure
        handler.NextAction = () => new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new System.Net.Http.StringContent("{not-json", System.Text.Encoding.UTF8, "application/json")
        };
        var jsonEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            generator.GenerateRecommendationAsync(AiModule.Social, SocialActor, pending));
        Assert.Contains("malformed JSON", jsonEx.Message, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class SatisfiedPrivacyGate : IAiPrivacyNoticeGate
    {
        public Task<AiPrivacyNoticeGateOutcome> EvaluateAsync(AiAuthorizedActor actor,
            CancellationToken cancellationToken=default) => Task.FromResult(AiPrivacyNoticeGateOutcome.Satisfied);
    }

    private static SocialContextualRecommendationGenerator CreateGenerator(StubResponseProvider provider) =>
        new(
            AccountsOptions,
            SocialOptions,
            provider,
            new StubConsentRepository(),
            new StubDispatchBoundary(),
            new StubSafetyGateway(),
            new StubAcknowledgementRepository());

    private sealed class StubResponseProvider : IAiResponseProvider
    {
        public bool Called { get; private set; }

        public Task<AiProviderResponse> GenerateAsync(AiProviderPrompt prompt, CancellationToken cancellationToken = default)
        {
            Called = true;
            return Task.FromResult(new AiProviderResponse("Generated text", false));
        }
    }

    private sealed class StubConsentRepository : IAiContextualConsentRepository
    {
        public Task<AiConsentLifecycle?> ReadLifecycleAsync(AiOperationReference operation, CancellationToken cancellationToken = default) =>
            Task.FromResult<AiConsentLifecycle?>(null);

        public Task<AiConsentResult> ApplyAsync(AiConsentRequest request, AiConsentLifecycle lifecycle, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AiConsentResult(AiConsentOutcome.Denied));

        public Task<AiConsentResult> ReadStatusAsync(AiConsentReference reference, AiConsentLifecycle lifecycle, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AiConsentResult(AiConsentOutcome.Denied));

        public Task<AiConsentResult> CheckPendingAsync(AiConsentPendingReference pending, AiConsentLifecycle lifecycle, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AiConsentResult(AiConsentOutcome.Denied));

        public Task<AiConsentSystemResult> InvalidateFromSystemAsync(AiConsentSystemInvalidation evidence, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AiConsentSystemResult(evidence, AiConsentSystemOutcome.Denied));
    }

    private sealed class StubDispatchBoundary : IAiProviderDispatchBoundary
    {
        public Task<AiProviderDispatchReceipt> DispatchAsync(AiProviderDispatchBinding binding, Func<CancellationToken, Task> send, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AiProviderDispatchReceipt(AiProviderDispatchOutcome.Unavailable));
    }

    private sealed class StubSafetyGateway : IAiSafetyReviewGateway
    {
        public Task<AiSafetyAssessmentResult> AssessAsync(AiSafetyAssessmentRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AiSafetyAssessmentResult(request.Subject, request.ContentDigest, Guid.NewGuid(), AiSafetyOutcome.PolicyUnavailable));

        public Task<AiReviewAcknowledgement> SubmitUserReportAsync(AiReviewRequestBinding request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<AiValidatedSafetyFlag?> ValidateFlagAsync(AiSafetySubject subject, Guid flagId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<AiReviewAcknowledgement> RouteValidatedFlagAsync(AiReviewRequestBinding request, AiValidatedSafetyFlag evidence, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class StubAcknowledgementRepository : IAiPrivacyAcknowledgementRepository
    {
        public Task<AiAcknowledgementResult> ReadAsync(AiAuthorizedActor actor, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AiAcknowledgementResult(AiAcknowledgementOutcome.Denied));

        public Task<AiAcknowledgementResult> AcknowledgeAsync(AiAuthorizedActor actor, string reviewedPolicyVersion, Guid operationId, AiAcknowledgementRevision? expectedRevision, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<AiAcknowledgementResult> RevokeAsync(AiAuthorizedActor actor, Guid operationId, AiAcknowledgementRevision? expectedRevision, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class MutablePrivacyGate : IAiPrivacyNoticeGate
    {
        public AiPrivacyNoticeGateOutcome Outcome { get; set; } = AiPrivacyNoticeGateOutcome.Satisfied;
        public Task<AiPrivacyNoticeGateOutcome> EvaluateAsync(AiAuthorizedActor actor, CancellationToken cancellationToken = default) =>
            Task.FromResult(Outcome);
    }

    private sealed class ConfigurableConsentRepository : IAiContextualConsentRepository
    {
        public AiConsentLifecycle? Lifecycle { get; set; }
        public AiConsentOutcome PendingOutcome { get; set; } = AiConsentOutcome.Denied;
        public Task<AiConsentLifecycle?> ReadLifecycleAsync(AiOperationReference operation, CancellationToken cancellationToken = default) => Task.FromResult(Lifecycle);
        public Task<AiConsentResult> ApplyAsync(AiConsentRequest request, AiConsentLifecycle lifecycle, CancellationToken cancellationToken = default) => Task.FromResult(new AiConsentResult(AiConsentOutcome.Denied));
        public Task<AiConsentResult> ReadStatusAsync(AiConsentReference reference, AiConsentLifecycle lifecycle, CancellationToken cancellationToken = default) => Task.FromResult(new AiConsentResult(AiConsentOutcome.Denied));
        public Task<AiConsentResult> CheckPendingAsync(AiConsentPendingReference pending, AiConsentLifecycle lifecycle, CancellationToken cancellationToken = default) => Task.FromResult(new AiConsentResult(PendingOutcome));
        public Task<AiConsentSystemResult> InvalidateFromSystemAsync(AiConsentSystemInvalidation evidence, CancellationToken cancellationToken = default) => Task.FromResult(new AiConsentSystemResult(evidence, AiConsentSystemOutcome.Denied));
    }

    private sealed class SyntheticHttpClientFactory(System.Net.Http.HttpMessageHandler handler) : System.Net.Http.IHttpClientFactory
    {
        public System.Net.Http.HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class SyntheticOpenAiHandler : System.Net.Http.HttpMessageHandler
    {
        public int CallCount { get; private set; }
        public string? LastAuthScheme { get; private set; }
        public string? LastBody { get; private set; }
        public Func<System.Net.Http.HttpResponseMessage>? NextAction { get; set; }

        protected override async Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            LastAuthScheme = request.Headers.Authorization?.Scheme;
            LastBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return NextAction!();
        }
    }
}
