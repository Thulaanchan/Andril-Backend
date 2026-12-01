using Andril.AI.ChatBox;
using Andril.AI.Interfaces;
using Andril.AI.Policies;
using Andril.AI.Services;
using Andril.API.Authentication;
using Andril.API.Extensions;
using Andril.API.Integrations.AI;
using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Andril.SecurityTests.AI;

public sealed class ContextualAiRequiredAuthoritiesTests
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task MissingRequiredAuthorityDeniesBeforeDatabaseOrProvider(bool dispatch, bool safety)
    {
        var provider = new Provider();
        // Unconfigured contexts intentionally cannot connect: dependency denial must precede them.
        var missing = !dispatch ? "dispatchBoundary" : "safetyGateway";
        var error = Assert.Throws<ArgumentNullException>(() => new SocialContextualRecommendationGenerator(
            new DbContextOptionsBuilder<AccountsDbContext>().Options,
            new DbContextOptionsBuilder<SocialDbContext>().Options, provider,
            consentRepository: new MissingAuthorityConsentRepository(),
            dispatchBoundary: dispatch ? new UnavailableAiProviderDispatchBoundary() : null!,
            safetyGateway: safety ? new Safety() : null!, acknowledgementRepository: null!));
        Assert.Equal(missing, error.ParamName);
        Assert.Equal(0,provider.Calls);
    }
    [Fact]
    public async Task UnavailableDefaultNeverInvokesProvider()
    {
        // Default boundary is independently tested without connecting to any database.
        var calls=0;
        var result=await new UnavailableAiProviderDispatchBoundary().DispatchAsync(
            new AiProviderDispatchBinding(new AiAuthorizedActor(Guid.NewGuid(),Guid.NewGuid(),AiModule.Social),Guid.NewGuid(),new AiAcknowledgementRevision(Guid.NewGuid(),1)),
            _=>{calls++;return Task.CompletedTask;});
        Assert.Equal(AiProviderDispatchOutcome.Unavailable,result.Outcome);Assert.Equal(0,calls);
        Assert.NotEqual(AiProviderDispatchOutcome.Sent,result.Outcome);
    }
    [Fact]
    public async Task GenericTransportCannotAuthorizeContextualExecution()
    {
        IAiProviderDispatchBoundary transport = new GenericOnlyDispatch();
        var actor = new AiAuthorizedActor(Guid.NewGuid(), Guid.NewGuid(), AiModule.Social);
        var operation = new Andril.AI.DTOs.AiOperationReference(actor, Guid.NewGuid(), Guid.NewGuid());
        var reference = new AiConsentReference(operation, new AiConsentPurpose("synthetic", "v1", "self"), Guid.NewGuid(), Guid.NewGuid());
        var pending = new AiConsentPendingReference(reference, Guid.NewGuid(), Guid.NewGuid()); var calls = 0;
        var result = await transport.DispatchContextualAsync(new(actor, operation.OperationId, new(Guid.NewGuid(), 1)),
            pending, _ => { calls++; return Task.CompletedTask; });
        Assert.Equal(AiProviderDispatchOutcome.Unavailable, result.Outcome);
        Assert.Equal(0, calls);
        Assert.Equal(0, ((GenericOnlyDispatch)transport).Calls);
    }
    private sealed class GenericOnlyDispatch : IAiProviderDispatchBoundary
    {
        internal int Calls;
        public Task<AiProviderDispatchReceipt> DispatchAsync(AiProviderDispatchBinding binding, Func<CancellationToken,Task> send,
            CancellationToken token = default) { Calls++; throw new InvalidOperationException("Generic transport must not be entered"); }
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    [InlineData("CustomDeployed")]
    public void DeployedEnvironmentRejectsDevelopmentIssuerConfiguration(string environment)
    {
        var configuration=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?> {
            ["SupabaseAuth:AllowLoopbackQaIssuer"]="true", ["SupabaseAuth:ProjectUrl"]="http://127.0.0.1:15431",
            ["SupabaseAuth:SigningAlgorithm"]="ES256" }).Build();
        Assert.NotEqual("Development",environment);
        Assert.Throws<InvalidOperationException>(()=>new ServiceCollection().AddSupabaseAuthentication(configuration,false));
        Assert.False(new SupabaseAuthOptions {AllowLoopbackQaIssuer=true,ProjectUrl="http://127.0.0.1:15431",SigningAlgorithm="ES256"}.TryGetIssuer(out _,false));
    }
    [Fact]
    public void ExplicitLocalDevelopmentIssuerIsRetained()
    {
        var options=new SupabaseAuthOptions {AllowLoopbackQaIssuer=true,ProjectUrl="http://127.0.0.1:15431",SigningAlgorithm="ES256"};
        Assert.True(options.TryGetIssuer(out _,true));
        options.AllowLoopbackQaIssuer=false;Assert.False(options.TryGetIssuer(out _,true));
    }
    // Constructor-only deny fixture; no database, provider or production authority implementation.
    private sealed class MissingAuthorityConsentRepository : IAiContextualConsentRepository
    {
        public Task<AiConsentLifecycle?> ReadLifecycleAsync(Andril.AI.DTOs.AiOperationReference operation, CancellationToken token = default) => throw new NotSupportedException();
        public Task<AiConsentResult> ApplyAsync(AiConsentRequest request, AiConsentLifecycle lifecycle, CancellationToken token = default) => throw new NotSupportedException();
        public Task<AiConsentResult> ReadStatusAsync(AiConsentReference reference, AiConsentLifecycle lifecycle, CancellationToken token = default) => throw new NotSupportedException();
        public Task<AiConsentResult> CheckPendingAsync(AiConsentPendingReference pending, AiConsentLifecycle lifecycle, CancellationToken token = default) => throw new NotSupportedException();
        public Task<AiConsentSystemResult> InvalidateFromSystemAsync(AiConsentSystemInvalidation evidence, CancellationToken token = default) => throw new NotSupportedException();
    }
    private sealed class Provider : IAiResponseProvider
    {
        internal int Calls;
        public Task<AiProviderResponse> GenerateAsync(AiProviderPrompt prompt,CancellationToken cancellationToken=default)
        {Calls++;throw new InvalidOperationException("Synthetic provider must never be invoked.");}
    }
    private sealed class Safety : IAiSafetyReviewGateway
    {
        public Task<AiSafetyAssessmentResult> AssessAsync(AiSafetyAssessmentRequest request,CancellationToken cancellationToken=default)=>throw new InvalidOperationException("No assessment expected.");
        public Task<AiReviewAcknowledgement> SubmitUserReportAsync(AiReviewRequestBinding request,CancellationToken cancellationToken=default)=>throw new NotSupportedException();
        public Task<AiValidatedSafetyFlag?> ValidateFlagAsync(AiSafetySubject subject,Guid flagId,CancellationToken cancellationToken=default)=>throw new NotSupportedException();
        public Task<AiReviewAcknowledgement> RouteValidatedFlagAsync(AiReviewRequestBinding request,AiValidatedSafetyFlag evidence,CancellationToken cancellationToken=default)=>throw new NotSupportedException();
    }
}
